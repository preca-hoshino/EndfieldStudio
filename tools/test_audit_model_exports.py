"""Focused motion-reference audit regressions; no game data."""

import json
from pathlib import Path
import tempfile
import unittest

from audit_model_exports import audit


class MotionAuditTests(unittest.TestCase):
    def test_missing_supplemental_motion_and_camera_references_fail(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / "model.fbx").write_bytes(b"Kaydara FBX Binary  \x00\x1a\x00" + b"\x00" * 4)
            model = {"Name": "OriginalFixture", "ModelFile": "model.fbx", "Animations": [{"Name": "Motion", "Keyframes": 1}]}
            report = {"Models": [model], "Success": True, "SplitAnimations": True}
            path = root / "model-report.json"

            def run():
                path.write_text(json.dumps(report), encoding="utf-8")
                return audit(root, list(root.iterdir()))

            self.assertFalse(run()["success"])
            motion = model["Animations"][0]
            motion.update(File="model.fbx", SourceControlFile="missing.fbx")
            self.assertFalse(run()["success"])
            motion["SourceControlFile"] = "model.fbx"
            motion["UnresolvedTransformFile"] = "missing.fbx"
            self.assertFalse(run()["success"])
            motion["UnresolvedTransformFile"] = "model.fbx"
            motion["SkeletalMorphBake"] = {"NonWeightControlChannels": [{"PathHash": 123}]}
            del motion["SourceControlFile"]
            self.assertFalse(run()["success"])
            motion["SourceControlFile"] = "model.fbx"
            motion["CameraAnimationFile"] = "missing.camera.json"
            self.assertFalse(run()["success"])
            (root / "missing.camera.json").write_text(json.dumps({"Name": "Motion", "Bindings": [{"ClassId": 20}]}))
            self.assertTrue(run()["success"])


if __name__ == "__main__":
    unittest.main()
