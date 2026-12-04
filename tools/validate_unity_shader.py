#!/usr/bin/env python3
"""Compile one standalone ShaderLab file in a fresh Built-in Unity project.

This deliberately checks only default keywords and the selected renderer; it
is not a visual-equivalence test or an exhaustive pass/variant validator.
"""
import argparse
import json
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--unity", required=True, type=Path, help="Unity editor executable")
    parser.add_argument("--shader", required=True, type=Path, help="Standalone .shader file")
    parser.add_argument("--unity-version", required=True, help="Exact Unity editor version")
    parser.add_argument("--report", required=True, type=Path, help="JSON report path")
    parser.add_argument("--log", required=True, type=Path, help="Unity editor log path")
    parser.add_argument("--graphics", choices=("d3d11", "vulkan", "metal", "glcore"), default="d3d11")
    parser.add_argument("--expect-center-rgba", help="Also blit pass 0 and check its center pixel (linear RRGGBBAA, tolerance 2)")
    parser.add_argument("--texture", action="append", default=[], metavar="PROPERTY=PNG",
                        help="Bind a linear PNG to a declared 2D material property (repeatable)")
    parser.add_argument("--shadow-texture", metavar="PROPERTY",
                        help="Bind a 4x4 comparison-depth fixture cleared to 0.5 (D3D11 pixel check)")
    parser.add_argument("--rgba8-textures", action="store_true", help="Force uncompressed linear RGBA32 for fixture textures")
    parser.add_argument("--texture-wrap", action="append", default=[], metavar="PROPERTY=U,V",
                        help="Override texture U/V wrap independently: repeat or clamp")
    parser.add_argument("--audit-textures", action="store_true", help="Report decoded RGBA8 hashes and texture settings")
    parser.add_argument("--constant-buffer", action="append", default=[], metavar="NAME=BIN",
                        help="Bind raw little-endian 16-byte constant-buffer rows (repeatable, requires pixel check)")
    parser.add_argument("--expect-rt1-rgba", help="Also check the second render target (requires --mesh)")
    for index in range(2):
        parser.add_argument(f"--clear-rt{index}", help="Explicit linear clear color (RRGGBBAA), independent of the expected pixel")
        parser.add_argument(f"--capture-rt{index}", type=Path, help="Save a linear RGBA PNG to a new file")
        parser.add_argument(f"--reference-rt{index}", type=Path, help="Compare every pixel to a 32x32 linear RGBA PNG (channel tolerance 2)")
    parser.add_argument("--mesh", type=Path, help="Draw an indexed JSON mesh instead of blitting (requires pixel check)")
    parser.add_argument("--timeout", type=int, default=300)
    args = parser.parse_args()
    unity, shader = args.unity.resolve(), args.shader.resolve()
    report, log = args.report.resolve(), args.log.resolve()
    if not unity.is_file() or not shader.is_file():
        parser.error("Unity executable and shader must exist")
    if report == log or report in (unity, shader) or log in (unity, shader):
        parser.error("Report, log, Unity executable and input shader must be distinct")
    if args.timeout < 1 or not args.unity_version.replace(".", "").replace("f", "").replace("a", "").replace("b", "").isdigit():
        parser.error("Invalid timeout or Unity version")
    if args.expect_center_rgba is not None and not re.fullmatch(r"[0-9a-fA-F]{8}", args.expect_center_rgba):
        parser.error("--expect-center-rgba must be eight hexadecimal digits (RRGGBBAA)")
    if args.expect_rt1_rgba is not None and (args.mesh is None or
            not re.fullmatch(r"[0-9a-fA-F]{8}", args.expect_rt1_rgba)):
        parser.error("--expect-rt1-rgba requires --mesh and eight hexadecimal digits (RRGGBBAA)")
    clears = [args.clear_rt0, args.clear_rt1]
    for index, (clear, expected) in enumerate(zip(clears, (args.expect_center_rgba, args.expect_rt1_rgba))):
        if clear is not None and (expected is None or not re.fullmatch(r"[0-9a-fA-F]{8}", clear)):
            parser.error(f"--clear-rt{index} requires a pixel check and eight hexadecimal digits")
    textures = {}
    for spec in args.texture:
        name, sep, file = spec.partition("=")
        png = Path(file).resolve()
        if (not sep or not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", name) or name in textures
                or png.suffix.lower() != ".png" or not png.is_file()):
            parser.error("--texture requires a unique property and an existing PNG: PROPERTY=PNG")
        if png in (report, log):
            parser.error("Texture input cannot also be the report or log")
        textures[name] = png
    shadow = args.shadow_texture
    if shadow is not None and (not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", shadow)
                               or shadow in textures or args.graphics != "d3d11" or args.expect_center_rgba is None):
        parser.error("--shadow-texture requires a unique property and a D3D11 pixel check")
    if (args.audit_textures or args.rgba8_textures) and not textures:
        parser.error("Texture auditing and format overrides require at least one --texture")
    wraps = {}
    for spec in args.texture_wrap:
        name, sep, modes = spec.partition("=")
        if not sep or name not in textures or name in wraps or not re.fullmatch(r"(?:repeat|clamp),(?:repeat|clamp)", modes):
            parser.error("--texture-wrap requires a unique bound property and two wrap modes: PROPERTY=U,V")
        wraps[name] = modes
    buffers = {}
    if args.constant_buffer and args.expect_center_rgba is None:
        parser.error("--constant-buffer requires --expect-center-rgba")
    if len(args.constant_buffer) > 16:
        parser.error("At most 16 constant buffers are supported")
    for spec in args.constant_buffer:
        name, sep, file = spec.partition("=")
        source = Path(file).resolve()
        if (not sep or not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", name) or name in buffers
                or source in (report, log) or not source.is_file()):
            parser.error("--constant-buffer requires a unique name and a distinct existing input: NAME=BIN")
        with source.open("rb") as stream:
            data = stream.read(65537)
        if not data or len(data) > 65536 or len(data) % 16:
            parser.error("Constant-buffer input must contain 1–4096 complete 16-byte rows")
        buffers[name] = data
    mesh_data = None
    if args.mesh is not None:
        mesh = args.mesh.resolve()
        if args.expect_center_rgba is None or mesh in (report, log) or not mesh.is_file():
            parser.error("--mesh requires an existing distinct mesh file and --expect-center-rgba")
        with mesh.open("rb") as stream:
            mesh_data = stream.read(8 * 1024 * 1024 + 1)
        if not mesh_data or len(mesh_data) > 8 * 1024 * 1024:
            parser.error("Mesh JSON must be nonempty and at most 8 MiB")
    captures, references = {}, {}
    for index in range(2):
        capture, reference = getattr(args, f"capture_rt{index}"), getattr(args, f"reference_rt{index}")
        if (capture or reference) and (args.expect_center_rgba if index == 0 else args.expect_rt1_rgba) is None:
            parser.error(f"RT{index} capture/reference requires the corresponding pixel check")
        if capture:
            captures[index] = capture.resolve()
        if reference:
            reference = reference.resolve()
            if reference in (report, log) or not reference.is_file():
                parser.error(f"RT{index} reference must be an existing, distinct PNG")
            with reference.open("rb") as stream:
                data = stream.read(1024 * 1024 + 1)
            if (len(data) > 1024 * 1024 or data[:24] !=
                    b"\x89PNG\r\n\x1a\n\x00\x00\x00\x0dIHDR\x00\x00\x00\x20\x00\x00\x00\x20"):
                parser.error(f"RT{index} reference must be a 32x32 PNG of at most 1 MiB")
            references[index] = data
    if len(set(captures.values())) != len(captures) or any(p.exists() or p in (report, log) for p in captures.values()):
        parser.error("Capture paths must be distinct new files")
    report.parent.mkdir(parents=True, exist_ok=True)
    log.parent.mkdir(parents=True, exist_ok=True)
    report.unlink(missing_ok=True)  # Never reuse an earlier run's verdict.
    # Unity's subprocess helpers can briefly keep a handle on its project on
    # Windows after the editor exits. Do not mask a valid report with cleanup errors.
    with tempfile.TemporaryDirectory(prefix="endfield-unity-shader-", ignore_cleanup_errors=True) as tmp:
        project = Path(tmp)
        editor = project / "Assets" / "Editor"
        editor.mkdir(parents=True)
        (project / "ProjectSettings").mkdir()
        (project / "ProjectSettings" / "ProjectVersion.txt").write_text(
            f"m_EditorVersion: {args.unity_version}\n", encoding="utf-8")
        shutil.copyfile(shader, project / "Assets" / "Test.shader")
        shutil.copyfile(Path(__file__).parent / "unity_shader_validation" / "ShaderValidation.cs", editor / "ShaderValidation.cs")
        command = [str(unity), "-batchmode", "-force-" + args.graphics, "-projectPath", str(project),
                   "-executeMethod", "EndfieldShaderValidation.Run", "-endfieldShaderReport", str(report), "-logFile", str(log)]
        if textures:
            texture_dir = project / "Assets" / "Inputs"
            texture_dir.mkdir()
            for index, png in enumerate(textures.values()):
                shutil.copyfile(png, texture_dir / f"{index}.png")
            command.extend(["-endfieldBindTextures", ",".join(textures)])
        if shadow is not None:
            command.extend(["-endfieldShadowTexture", shadow])
        if wraps:
            command.extend(["-endfieldTextureWraps", ";".join(wraps.get(name, "-") for name in textures)])
        if args.audit_textures:
            command.append("-endfieldAuditTextures")
        if args.rgba8_textures:
            command.append("-endfieldRgba8Textures")
        if buffers:
            buffer_dir = project / "ProbeBuffers"
            buffer_dir.mkdir()
            for index, data in enumerate(buffers.values()):
                (buffer_dir / f"{index}.bin").write_bytes(data)
            command.extend(["-endfieldBindBuffers", ",".join(buffers)])
        if mesh_data is not None:
            (project / "ProbeMesh.json").write_bytes(mesh_data)
            command.append("-endfieldDrawMesh")
        if args.expect_center_rgba is not None:
            command.extend(["-endfieldExpectedCenter", args.expect_center_rgba.upper()])
        if args.expect_rt1_rgba is not None:
            command.extend(["-endfieldExpectedRt1", args.expect_rt1_rgba.upper()])
        for index, clear in enumerate(clears):
            if clear is not None:
                command.extend([f"-endfieldClearRt{index}", clear.upper()])
        for index, data in references.items():
            (project / f"ReferenceRt{index}.png").write_bytes(data)
        for index in captures:
            (project / f"CaptureRt{index}").touch()
        try:
            process = subprocess.run(command, timeout=args.timeout, check=False)
        except subprocess.TimeoutExpired:
            print(f"Unity timed out; see {log}", file=sys.stderr)
            return 2
        if not report.is_file():
            print(f"Unity produced no report (exit {process.returncode}); see {log}", file=sys.stderr)
            return 2
        try:
            result = json.loads(report.read_text(encoding="utf-8-sig"))
        except (OSError, ValueError) as exc:
            print(f"Invalid Unity report: {exc}; see {log}", file=sys.stderr)
            return 2
        expected_device = {"d3d11": "Direct3D11", "vulkan": "Vulkan", "metal": "Metal", "glcore": "OpenGLCore"}[args.graphics]
        device_matches = result.get("graphics_device") == expected_device and result.get("unity_version") == args.unity_version
        render_matches = (args.expect_center_rgba is None or
                          (result.get("render_checked") is True and result.get("render_success") is True
                           and result.get("expected_center_rgba") == args.expect_center_rgba.upper()))
        bound = result.get("bound_textures")
        textures_match = not textures or (isinstance(bound, list) and sorted(bound) == sorted(textures))
        if args.audit_textures:
            audits = result.get("texture_audits") or []
            textures_match &= [a.get("property") for a in audits if isinstance(a, dict)] == list(textures)
        mesh_matches = mesh_data is None or (result.get("draw_mode") == "mesh" and result.get("mesh_triangles", 0) > 0)
        rt1_matches = args.expect_rt1_rgba is None or (result.get("rt1_success") is True and
                      result.get("expected_rt1_rgba") == args.expect_rt1_rgba.upper())
        buffers_match = not buffers or result.get("submitted_constant_buffers") == list(buffers)
        references_match = all((result.get(f"rt{index}_summary") or {}).get("reference_checked") is True
                               for index in references)
        clears_match = all(clear is None or (result.get(f"rt{index}_summary") or {}).get("clear_rgba") == clear.upper()
                           for index, clear in enumerate(clears))
        captures_written = True
        for index, destination in captures.items():
            generated = project / f"CaptureRt{index}.png"
            if not generated.is_file():
                captures_written = False
                continue
            try:
                destination.parent.mkdir(parents=True, exist_ok=True)
                with destination.open("xb") as stream:
                    stream.write(generated.read_bytes())
            except OSError as exc:
                print(f"Cannot save capture {destination}: {exc}", file=sys.stderr)
                captures_written = False
        success = (references_match and clears_match and captures_written and process.returncode == 0 and result.get("success") is True and device_matches
                   and render_matches and textures_match and buffers_match and mesh_matches and rt1_matches
                   and (shadow is None or result.get("bound_shadow_texture") == shadow))
        if not device_matches and result.get("success") is True:
            print(f"Unity version/graphics mismatch: {result.get('unity_version')} / {result.get('graphics_device')}", file=sys.stderr)
        print(f"Unity shader validation: {'PASS' if success else 'FAIL'}; report={report}; log={log}")
        return 0 if success else 1


if __name__ == "__main__":
    sys.exit(main())
