#!/usr/bin/env python3
"""Prepare a diagnostic mesh for the non-instanced UV/UV2/Custom1XYZW layout.

Inputs are an EndfieldStudio VFX mesh OBJ and its sibling ParticleSystem JSON
(not a generic OBJ importer or a reconstruction of the entire particle system).
"""
import argparse
import json
import math
from pathlib import Path


def sample(curve, age):
    scale = curve["scalar"]
    if curve["minMaxState"] == 0:
        return scale
    keys = curve["maxCurve"]["m_Curve"]
    if (curve["minMaxState"] != 1 or not keys or
            any(k["weightedMode"] != 0 for k in keys) or
            any(a["time"] >= b["time"] for a, b in zip(keys, keys[1:]))):
        raise ValueError("expected a constant or a strictly ordered unweighted curve")
    if not keys[0]["time"] <= age <= keys[-1]["time"]:
        raise ValueError("sample outside curve key range (wrap modes are not implemented)")
    if len(keys) == 1:
        return scale * keys[0]["value"]
    for a, b in zip(keys, keys[1:]):
        if a["time"] <= age <= b["time"]:
            dt = b["time"] - a["time"]
            t = (age - a["time"]) / dt
            return scale * ((2*t**3 - 3*t**2 + 1) * a["value"] +
                            (t**3 - 2*t**2 + t) * dt * a["outSlope"] +
                            (-2*t**3 + 3*t**2) * b["value"] +
                            (t**3 - t**2) * dt * b["inSlope"])
    raise ValueError("no segment for particle age")


def vector(*values):
    if not all(math.isfinite(x) for x in values):
        raise ValueError("non-finite mesh or particle data")
    return dict(zip("xyzw", values))


def prepare(obj, mesh, particle, age):
    if not 0 <= age <= 1:
        raise ValueError("particle age must be normalized to [0, 1]")
    if not obj.startswith("# Endfield mesh; Unity X axis mirrored, triangle winding reversed;"):
        raise ValueError("expected EndfieldStudio mesh OBJ with documented axis conversion")
    custom = particle["details"]["tree"]["CustomDataModule"]
    if particle["type"] != "ParticleSystem" or not custom["enabled"] or custom["mode0"] != 1 or custom["vectorComponentCount0"] != 4:
        raise ValueError("expected enabled four-component Custom1 vector")
    uv1 = vector(*(sample(custom[f"vector0_{i}"], age) for i in range(4)))
    positions, triangles = [], []
    for line in obj.splitlines():
        parts = line.split()
        if parts and parts[0] == "v":
            x, y, z = map(float, parts[1:])
            positions.append(vector(-x, y, z))
        elif parts and parts[0] == "f":
            a, b, c = (int(p.split("/")[0]) - 1 for p in parts[1:])
            triangles.extend((c, b, a))
    n = len(positions)
    if (mesh["type"] != "Mesh" or not n or not triangles or min(triangles) < 0 or max(triangles) >= n or
            mesh["details"]["m_VertexCount"] != n or mesh["details"]["triangles"] * 3 != len(triangles)):
        raise ValueError("OBJ and mesh metadata extents disagree")
    details = mesh["details"]
    uv, uv2 = details["m_UV0"], details["m_UV1"]
    if uv2 is None:
        uv2 = uv  # measured in the stock Unity non-instanced BakeMesh fixture
    if uv is None or len(uv) != 2*n or len(uv2) != 2*n:
        raise ValueError("expected two-component source UV channels")
    return dict(positions=positions, triangles=triangles, colors=[vector(1, 1, 1, 1)] * n,
                uv0=[vector(*uv[i:i+2], *uv2[i:i+2]) for i in range(0, 2*n, 2)], uv1=[uv1] * n)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mesh", type=Path, required=True, help="VFX mesh JSON sidecar")
    parser.add_argument("--obj", type=Path, required=True, help="corresponding project-exported OBJ")
    parser.add_argument("--particle", type=Path, required=True, help="VFX ParticleSystem JSON sidecar")
    parser.add_argument("--age", type=float, required=True, help="normalized particle age")
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    try:
        result = prepare(args.obj.read_text(encoding="utf-8-sig"), json.loads(args.mesh.read_bytes()),
                         json.loads(args.particle.read_bytes()), args.age)
        with args.out.open("x", encoding="utf-8") as stream:
            json.dump(result, stream, allow_nan=False)
    except (OSError, KeyError, TypeError, ValueError) as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
