using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

// Copy alongside ComparisonSampler.shader in a scratch Built-in project
// (put this script under Assets/Editor). Run -executeMethod ComparisonSamplerCheck.Run.
public static class ComparisonSamplerCheck
{
    public static void Run()
    {
        RenderTexture shadow = null, output = null;
        Texture2D pixel = null;
        Material material = null;
        var previous = RenderTexture.active;
        int exitCode = 1;
        try
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11 || GraphicsSettings.currentRenderPipeline != null)
                throw new InvalidOperationException("Comparison fixture requires Built-in / Direct3D11");
            var shader = Shader.Find("EndfieldStudio/Diagnostics/ComparisonSampler");
            if (!shader || !shader.isSupported) throw new InvalidOperationException("Comparison fixture shader not supported");
            material = new Material(shader);
            var descriptor = new RenderTextureDescriptor(4, 4, RenderTextureFormat.Shadowmap, 24)
            {
                shadowSamplingMode = ShadowSamplingMode.CompareDepths,
            };
            shadow = new RenderTexture(descriptor) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            output = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            if (!shadow.Create() || !output.Create()) throw new InvalidOperationException("Cannot create fixture targets");
            pixel = new Texture2D(1, 1, TextureFormat.RGBA32, false, true);
            // The middle value is invariant under Unity's reversed-Z clear conversion.
            RenderTexture.active = shadow;
            GL.Clear(true, false, Color.black, 0.5f);
            RenderTexture.active = output;
            GL.Clear(false, true, Color.blue);
            Graphics.Blit(shadow, output, material, 0);
            RenderTexture.active = output;
            pixel.ReadPixels(new Rect(2, 2, 1, 1), 0, 0);
            Color32 c = pixel.GetPixels32()[0];
            Debug.Log($"Comparison fixture {Application.unityVersion} / {SystemInfo.graphicsDeviceType}: {c.r:X2}{c.g:X2}{c.b:X2}{c.a:X2}");
            // Both native Greater and GreaterEqual produce this uniform-depth pixel.
            if (c.r != 0 || c.g != 255 || c.b != 0 || c.a != 255 || ShaderUtil.ShaderHasError(shader))
                throw new InvalidOperationException("Comparison pixel did not match the native uniform-depth control (00FF00FF)");
            Graphics.Blit(null, shadow, material, 1);
            Graphics.Blit(shadow, output, material, 0);
            RenderTexture.active = output;
            pixel.ReadPixels(new Rect(2, 2, 1, 1), 0, 0);
            c = pixel.GetPixels32()[0];
            Debug.Log($"Comparison split depth: {c.r:X2}{c.g:X2}{c.b:X2}{c.a:X2}");
            if (Math.Abs(c.r - 128) > 1 || Math.Abs(c.g - 128) > 1 || c.b != 0 || c.a != 0 || ShaderUtil.ShaderHasError(shader))
                throw new InvalidOperationException("Split depth did not match linear Greater (80800000 within one unit)");
            pixel.ReadPixels(new Rect(1, 2, 1, 1), 0, 0);
            c = pixel.GetPixels32()[0];
            Debug.Log($"Comparison depth endpoints: {c.r:X2}{c.g:X2}{c.b:X2}{c.a:X2}");
            if (c.r != 0 || c.g != 255 || c.b != 0 || c.a != 255)
                throw new InvalidOperationException("Split fixture did not contain exact depth endpoints");
            // The rightmost column contains the address sample regardless of Y orientation.
            pixel.ReadPixels(new Rect(3, 2, 1, 1), 0, 0);
            c = pixel.GetPixels32()[0];
            Debug.Log($"Comparison out-of-range U: {c.r:X2}{c.g:X2}{c.b:X2}{c.a:X2}");
            if (c.r != 255 || c.g != 0 || c.b != 0 || c.a != 255)
                throw new InvalidOperationException("Out-of-range U did not match the native Clamp control (FF0000FF)");
            exitCode = 0;
        }
        catch (Exception ex) { Debug.LogException(ex); }
        finally
        {
            RenderTexture.active = previous;
            foreach (var resource in new UnityEngine.Object[] { shadow, output, material, pixel })
                if (resource) UnityEngine.Object.DestroyImmediate(resource);
        }
        EditorApplication.Exit(exitCode);
    }
}
