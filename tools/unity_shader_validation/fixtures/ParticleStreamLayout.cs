using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

// Copy into Assets/Editor in a scratch Built-in project and run with
// -executeMethod ParticleStreamLayout.Run. This measures stock Unity packing,
// not the vertex layout of a draw captured from Endfield.
public static class ParticleStreamLayout
{
    public static void Run()
    {
        var owner = new GameObject("Particle stream probe");
        var cameraOwner = new GameObject("Bake camera");
        var source = new Mesh();
        var baked = new Mesh();
        Material material = null;
        try
        {
            var camera = cameraOwner.AddComponent<Camera>();
            camera.transform.position = new Vector3(0, 0, -5);
            var ps = owner.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.playOnAwake = false;
            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            source.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
            source.normals = new[] { Vector3.forward, Vector3.forward, Vector3.forward };
            source.uv = new[] { new Vector2(.125f, .25f), Vector2.right, Vector2.up };
            source.uv2 = new[] { new Vector2(.375f, .5f), Vector2.up, Vector2.right };
            source.triangles = new[] { 0, 1, 2 };
            var renderer = owner.GetComponent<ParticleSystemRenderer>();
            renderer.renderMode = ParticleSystemRenderMode.Mesh;
            renderer.mesh = source;
            renderer.enableGPUInstancing = false;
            material = new Material(Shader.Find("Particles/Standard Unlit"));
            renderer.sharedMaterial = material;
            renderer.SetActiveVertexStreams(new List<ParticleSystemVertexStream> {
                ParticleSystemVertexStream.Position, ParticleSystemVertexStream.Normal,
                ParticleSystemVertexStream.Color, ParticleSystemVertexStream.UV,
                ParticleSystemVertexStream.UV2, ParticleSystemVertexStream.Custom1XYZW
            });
            var emission = ps.emission;
            emission.enabled = false;
            ps.Simulate(0, true, true);
            ps.SetParticles(new[] { new ParticleSystem.Particle { position = Vector3.zero,
                startSize = 1, startLifetime = 10, remainingLifetime = 10, startColor = Color.white } }, 1);
            var custom = new Vector4(.625f, .75f, .875f, 1f);
            var customData = ps.customData;
            customData.enabled = true;
            customData.SetMode(ParticleSystemCustomData.Custom1, ParticleSystemCustomDataMode.Vector);
            customData.SetVectorComponentCount(ParticleSystemCustomData.Custom1, 4);
            for (int i = 0; i < 4; i++)
                customData.SetVector(ParticleSystemCustomData.Custom1, i, new ParticleSystem.MinMaxCurve(custom[i]));
            ps.Simulate(.05f, true, false);
            var particleData = new List<Vector4>();
            if (ps.GetCustomParticleData(particleData, ParticleSystemCustomData.Custom1) != 1 || particleData[0] != custom)
                throw new InvalidDataException("Particle simulation did not produce the expected Custom1 value");
            renderer.BakeMesh(baked, camera, ParticleSystemBakeMeshOptions.Default);
            if (baked.vertexCount != 3) throw new InvalidDataException($"Expected 3 baked vertices; got {baked.vertexCount}");
            var lines = new List<string> { $"Unity {Application.unityVersion}; API {SystemInfo.graphicsDeviceType}" };
            ExpectChannel(0, new Vector4(.125f, .25f, .375f, .5f));
            ExpectChannel(1, custom);

            void ExpectChannel(int channel, Vector4 first)
            {
                var values = new List<Vector4>();
                baked.GetUVs(channel, values);
                if (baked.GetVertexAttributeDimension(VertexAttribute.TexCoord0 + channel) != 4 ||
                    values.Count != baked.vertexCount || values[0] != first ||
                    (channel == 1 && values.Exists(value => value != first)))
                    throw new InvalidDataException($"Unexpected baked TEXCOORD{channel} layout");
            }
            var uv = new List<Vector4>();
            for (int channel = 0; channel < 8; channel++)
            {
                var attribute = VertexAttribute.TexCoord0 + channel;
                if (!baked.HasVertexAttribute(attribute)) continue;
                baked.GetUVs(channel, uv);
                lines.Add(FormattableString.Invariant($"TEXCOORD{channel} dim={baked.GetVertexAttributeDimension(attribute)} first=({uv[0].x}, {uv[0].y}, {uv[0].z}, {uv[0].w})"));
            }
            // The archived source mesh has UV0 but no UV2. Bake again after
            // assigning a distinct mesh so renderer-side mesh caches cannot
            // retain the first test's UV2 channel.
            var withoutUv2 = UnityEngine.Object.Instantiate(source);
            try
            {
                withoutUv2.SetUVs(1, new List<Vector2>());
                if (withoutUv2.HasVertexAttribute(VertexAttribute.TexCoord1))
                    throw new InvalidDataException("The second source mesh still has UV2");
                renderer.mesh = withoutUv2;
                baked.Clear(false);
                renderer.BakeMesh(baked, camera, ParticleSystemBakeMeshOptions.Default);
                if (baked.vertexCount != 3) throw new InvalidDataException($"Expected 3 baked vertices without UV2; got {baked.vertexCount}");
                for (int channel = 0; channel <= 1; channel++)
                {
                    baked.GetUVs(channel, uv);
                    lines.Add(FormattableString.Invariant($"without UV2: TEXCOORD{channel} dim={baked.GetVertexAttributeDimension(VertexAttribute.TexCoord0 + channel)} first=({uv[0].x}, {uv[0].y}, {uv[0].z}, {uv[0].w})"));
                }
                ExpectChannel(0, new Vector4(.125f, .25f, .125f, .25f));
                baked.GetUVs(0, uv);
                if (uv.Exists(value => value.x != value.z || value.y != value.w))
                    throw new InvalidDataException("Missing UV2 must repeat UV0 on every baked vertex");
                ExpectChannel(1, custom);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(withoutUv2);
            }
            File.WriteAllLines("ParticleStreamLayout.txt", lines);
            EditorApplication.Exit(0);
        }
        catch (Exception error)
        {
            Debug.LogException(error);
            EditorApplication.Exit(1);
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(owner);
            UnityEngine.Object.DestroyImmediate(cameraOwner);
            UnityEngine.Object.DestroyImmediate(source);
            UnityEngine.Object.DestroyImmediate(baked);
            UnityEngine.Object.DestroyImmediate(material);
        }
    }
}
