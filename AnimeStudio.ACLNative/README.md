# Endfield ACL decoder

This small C ABI wrapper decodes the ACL 2.x transform and scalar buffers used by
Endfield animations. The C# binding adapter lives in
[EndfieldAclDecoder.cs](../AnimeStudio.Utility/ACL/EndfieldAclDecoder.cs).
Transform output is frame-major, then track-major, with ten floats per track:
quaternion XYZW, translation XYZ, scale XYZ. Scalars use one float per track.

The checked-in Windows x64 library is
[endfieldacl.dll](../AnimeStudio.Libraries/x64/endfieldacl.dll). Rebuild it from a
PowerShell terminal with Git and Visual Studio C++ x64 build tools installed:

```powershell
./AnimeStudio.ACLNative/build.ps1
```

The script fetches exact ACL and RTM revisions into the ignored local work
directory. It does not depend on the current upstream branches. Full dependency
licenses and revisions appear in [THIRD-PARTY-NOTICES.md](./THIRD-PARTY-NOTICES.md).
The generated DLL uses the standard Visual C++ runtime, matching the existing
Windows native dependencies in this project.

To regenerate the original synthetic regression fixture:

```powershell
./AnimeStudio.ACLNative/build.ps1 -GenerateFixture ./ExtractedAssets/_work/synthetic-transform.acl
[Convert]::ToBase64String([IO.File]::ReadAllBytes('./ExtractedAssets/_work/synthetic-transform.acl'))
[Convert]::ToBase64String([IO.File]::ReadAllBytes('./ExtractedAssets/_work/synthetic-transform.acl.root'))
```

The fixture generator creates two bones and three frames: a moving parent and a
rotating child with constant scale, plus a corresponding scalar root-motion
buffer with the `.root` suffix. It contains no game bytes. Its Base64 form is
embedded in [EndfieldAclRegression.cs](../AnimeStudio.Endfield.Tests/EndfieldAclRegression.cs).

The binding adapter restores Endfield's byte-aligned, MSB-first position,
rotation, and scale mask planes, as well as explicit constant/default bindings.
Unity-to-FBX handedness conversion remains in the existing model converter.
Root displacement is already baked into the transform tracks identified by
`RootPosIndex` and `RootRotIndex`. The separate scalar root buffer includes
auxiliary humanoid body/foot data; the adapter decodes and validates it and
returns it to callers without applying displacement twice. A root-only clip
without a skeletal transform map fails explicitly.
The native API validates header dimensions, declared size and the ACL payload
hash before decompression. Both layers limit a single decoded buffer to 512 MiB.
