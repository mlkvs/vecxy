using System.Numerics;
using Silk.NET.OpenGL;
using Vecxy.Assets;
using Vecxy.Scene;

namespace Vecxy.Rendering;

public sealed partial class RenderingModule
{
    private object _lightingContext = new();
    private AssetRef<ShaderAsset>? _depthSource, _ssaoSource, _blurSource, _hdrSource;
    private SceneRenderTarget? _lightingDepth, _aoRaw, _aoBlur, _aoFinal;
    // A stationary camera can reuse both passes while depth inputs stay identical.
    private readonly record struct DepthKey(Matrix4x4 ViewProjection, Matrix4x4 Projection,
        int Width, int Height, bool Wireframe, int DepthVersion, int AoVersion, int BlurVersion,
        float Radius, float Bias, float Strength, int Samples, float Distance, float Sharpness);
    private sealed class DepthHistory
    {
        public DepthKey Key;
        public readonly List<ulong> Revisions = [];
    }
    private DepthHistory? _depthHistory;
    private bool _aoReady, _linearRendering, _drawingViewModel, _depthCullReady;

    private static readonly string[] SsaoKernelNames = Enumerable.Range(0, 64).Select(i => $"uKernel[{i}]").ToArray();
    private readonly Dictionary<int, Vector3[]> SsaoKernels = [];

    private Vector3[] GetSsaoKernel(int samples)
    {
        if (SsaoKernels.TryGetValue(samples, out var existing)) return existing;
        var kernel = new Vector3[samples];
        for (var i = 0; i < samples; i++)
        {
            var z = .1f + .9f * ((i + .5f) / samples);
            var phi = i * 2.39996323f;
            var fraction = i * .61803399f - MathF.Floor(i * .61803399f);
            var scale = .15f + .85f * fraction * fraction;
            var radius = MathF.Sqrt(1 - z * z);
            kernel[i] = new Vector3(MathF.Cos(phi) * radius, MathF.Sin(phi) * radius, z) * scale;
        }
        SsaoKernels.Add(samples, kernel);
        return kernel;
    }

    private void PrepareLightingBuffers(SceneInstance scene, Camera camera, Matrix4x4 viewProjection,
        SceneLighting lighting, SceneRenderTarget target)
    {
        _lightingContext = new object();
        var quality = camera.RenderQuality;
        _linearRendering = quality.Hdr;
        _aoReady = false;
        _depthCullReady = false;
        CollectMeshRenderers(scene, camera);
        PrepareDepthCasters(scene);
        _profiler?.Begin("Shadows", statistics.DrawCalls);
        RenderShadowMaps(camera, lighting, quality.Shadows);
        _profiler?.End(statistics.DrawCalls);
        _profiler?.Begin("SSAO", statistics.DrawCalls);
        _depthSource ??= assets.Load<ShaderAsset>("Shaders/LightingDepth.glsl");
        _lightingDepth ??= new SceneRenderTarget(device, sampleDepth: true);
        _lightingDepth.EnsureSize(target.Width, target.Height);
        _depthCullReady = _depthCasters.All(caster => caster.Renderer.UsesStandardGeometry);
        var ao = quality.Ssao;
        bool useAo = ao.Enabled && ao.Strength > 0;
        if (useAo)
        {
            _ssaoSource ??= assets.Load<ShaderAsset>("Shaders/PostProcessing/Ssao.glsl");
            _blurSource ??= assets.Load<ShaderAsset>("Shaders/PostProcessing/SsaoBlur.glsl");
        }
        var projection = camera.GetProjectionMatrix(target.Width / (float)target.Height);
        var key = new DepthKey(viewProjection, projection, target.Width, target.Height, Wireframe, _depthSource.Version,
            useAo ? _ssaoSource!.Version : -1, useAo ? _blurSource!.Version : -1,
            ao.Radius, ao.Bias, ao.Strength, ao.Samples, ao.MaxDistance, ao.BlurSharpness);
        _depthHistory ??= new DepthHistory();
        if (_depthHistory.Key == key && SameCasters(_depthHistory.Revisions, _depthCasters))
        {
            _aoReady = useAo;
            _profiler?.End(statistics.DrawCalls);
            target.Bind(device);
            device.GL.Enable(EnableCap.DepthTest);
            device.GL.DepthMask(true);
            return;
        }
        _lightingDepth.Bind(device);
        var gl = device.GL;
        gl.Enable(EnableCap.DepthTest);
        gl.DepthMask(true);
        gl.Disable(EnableCap.Blend);
        gl.Clear(ClearBufferMask.DepthBufferBit);
        gl.ColorMask(false, false, false, false);
        try { DrawLightingDepth(viewProjection, shaders.Get(_depthSource)); }
        finally { gl.ColorMask(true, true, true, true); }

        if (useAo)
        {
            _aoRaw ??= new SceneRenderTarget(device, singleChannel: true, depthBuffer: false);
            _aoBlur ??= new SceneRenderTarget(device, singleChannel: true, depthBuffer: false);
            _aoFinal ??= new SceneRenderTarget(device, singleChannel: true, depthBuffer: false);
            _aoRaw.EnsureSize(target.Width, target.Height);
            _aoBlur.EnsureSize(target.Width, target.Height);
            _aoFinal.EnsureSize(target.Width, target.Height);
            var shader = shaders.Get(_ssaoSource!);
            BeginLightingPass(shader, _aoRaw);
            _lightingDepth.BindDepthTexture(1);
            shader.Set("uDepth", 1);
            Matrix4x4.Invert(projection, out var inverseProjection);
            shader.Set("uProjection", projection);
            shader.Set("uInverseProjection", inverseProjection);
            shader.Set("uRadius", quality.Ssao.Radius);
            shader.Set("uBias", quality.Ssao.Bias);
            shader.Set("uStrength", quality.Ssao.Strength);
            shader.Set("uSamples", quality.Ssao.Samples);
            var kernel = GetSsaoKernel(quality.Ssao.Samples);
            for (var i = 0; i < kernel.Length; i++) shader.Set(SsaoKernelNames[i], kernel[i]);
            shader.Set("uMaxDistance", quality.Ssao.MaxDistance);
            DrawLightingQuad(shader);
            shader = shaders.Get(_blurSource!);
            BlurAo(shader, _aoRaw, _aoBlur, Vector2.UnitX, camera);
            BlurAo(shader, _aoBlur, _aoFinal, Vector2.UnitY, camera);
            _aoReady = true;
        }
        _depthHistory.Key = key;
        RememberCasters(_depthHistory.Revisions, _depthCasters);
        _profiler?.End(statistics.DrawCalls);
        target.Bind(device);
        device.GL.Enable(EnableCap.DepthTest);
        device.GL.DepthMask(true);
    }

    private void BlurAo(Shader shader, SceneRenderTarget input, SceneRenderTarget output, Vector2 axis, Camera camera)
    {
        BeginLightingPass(shader, output);
        input.BindColorTexture(0);
        _lightingDepth!.BindDepthTexture(1);
        shader.Set("uAo", 0);
        shader.Set("uDepth", 1);
        shader.Set("uAxis", axis);
        shader.Set("uNearFar", new Vector2(camera.NearPlane, camera.FarPlane));
        shader.Set("uOrthographic", camera.Projection == ECameraProjection.Orthographic ? 1 : 0);
        shader.Set("uSharpness", camera.RenderQuality.Ssao.BlurSharpness);
        DrawLightingQuad(shader);
    }

    private void BeginLightingPass(Shader shader, SceneRenderTarget output)
    {
        output.Bind(device);
        device.GL.Disable(EnableCap.DepthTest);
        device.GL.Disable(EnableCap.Blend);
        device.GL.DepthMask(false);
        shader.Bind();
        shader.Set("uResolution", new Vector2(output.Width, output.Height));
    }

    private void DrawLightingQuad(Shader shader)
    {
        shader.Set("uTransform", Matrix4x4.CreateScale(2, 2, 1));
        _fullscreenQuad!.Draw();
        statistics.RecordDraw();
        device.GL.DepthMask(true);
    }

    private void ResolveHdr(Camera camera, SceneRenderTarget input, SceneRenderTarget output)
    {
        _hdrSource ??= assets.Load<ShaderAsset>("Shaders/PostProcessing/Tonemap.glsl");
        var shader = shaders.Get(_hdrSource);
        BeginLightingPass(shader, output);
        input.BindColorTexture(0);
        shader.Set("uSceneTexture", 0);
        shader.Set("uHdr", camera.RenderQuality.Hdr ? 1 : 0);
        shader.Set("uTonemapping", (int)camera.RenderQuality.Tonemapping);
        shader.Set("uExposureCompensation", camera.RenderQuality.ExposureCompensation);
        DrawLightingQuad(shader);
        PreserveWorldSurfaces(input, output);
    }

    private void ApplyLightingBuffers(Shader shader, Camera camera)
    {
        shader.Set("uPointShadowsArray", 9);
        shader.Set("uPointShadow0", 9);
        shader.Set("uPointShadow1", 10);
        shader.Set("uPointShadow2", 11);
        shader.Set("uPointShadow3", 12);
        shader.Set("uWorldDepth", 13);
        shader.Set("uDepthCullEnabled", _depthCullReady && !_drawingViewModel ? 1 : 0);
        if (_depthCullReady && !_drawingViewModel)
        {
            _lightingDepth!.BindDepthTexture(13);
            shader.Set("uRenderSize", new Vector2(_lightingDepth.Width, _lightingDepth.Height));
        }
        shader.Set("uSsao", 14);
        shader.Set("uShadowTexture", 15);
        shader.Set("uLinearOutput", _linearRendering ? 1 : 0);
        shader.Set("uSsaoEnabled", _aoReady && !_drawingViewModel ? 1 : 0);
        if (_aoReady && !_drawingViewModel)
        {
            _aoFinal!.BindColorTexture(14);
            shader.Set("uSsao", 14);
            shader.Set("uRenderSize", new Vector2(_aoFinal.Width, _aoFinal.Height));
        }
        BindShadows(shader, camera.RenderQuality.Shadows);
    }

    private void DrawLightingDepth(Matrix4x4 viewProjection, Shader shader)
    {
        shader.Bind();
        foreach (var caster in _depthCasters)
        {
            if (!IntersectsLightFrustum(caster.Renderer, caster.Model, viewProjection)) continue;
            BindDepthAlpha(caster.Alpha, shader);
            DrawMeshGeometry(caster.Renderer, shader, caster.Model, viewProjection);
        }
    }

    internal static bool IntersectsLightFrustum(MeshRenderer renderer, Matrix4x4 model, Matrix4x4 viewProjection)
    {
        // Animated vertices can move outside the bind-pose bounds.
        if (renderer is SkinnedMeshRenderer) return true;
        var min = renderer.Mesh.BoundsMin;
        var max = renderer.Mesh.BoundsMax;
        var matrix = model * viewProjection;
        var outside = 63;
        for (var corner = 0; corner < 8; corner++)
        {
            var p = Vector4.Transform(new Vector4(
                (corner & 1) == 0 ? min.X : max.X,
                (corner & 2) == 0 ? min.Y : max.Y,
                (corner & 4) == 0 ? min.Z : max.Z, 1), matrix);
            var planes = (p.X < -p.W ? 1 : 0) | (p.X > p.W ? 2 : 0) |
                (p.Y < -p.W ? 4 : 0) | (p.Y > p.W ? 8 : 0) |
                (p.Z < -p.W ? 16 : 0) | (p.Z > p.W ? 32 : 0);
            outside &= planes;
            if (outside == 0) return true;
        }
        return false;
    }

    private DepthAlpha ResolveDepthAlpha(Material material)
    {
        var alpha = 1f;
        var tiling = Vector2.One;
        var offset = Vector2.Zero;
        var sampler = TextureSamplerState.Default;
        Texture? texture = null;
        foreach (var (key, value) in material.Parameters)
        {
            if ((key is "uColor" or "uTint") && value is VectorMaterialParameter tint) alpha *= tint.Value.W;
            if (key != "uTexture") continue;
            switch (value)
            {
                case TextureMaterialParameter reference when !reference.Texture.HasError:
                    texture = textures.Get(reference.Texture);
                    (tiling, offset, sampler) = (reference.Tiling, reference.Offset, reference.Sampler);
                    break;
                case EmbeddedTextureMaterialParameter embedded:
                    texture = textures.Get(embedded.Texture);
                    (tiling, offset, sampler) = (embedded.Tiling, embedded.Offset, embedded.Sampler);
                    break;
            }
        }
        return new DepthAlpha(texture ?? textures.GetWhite(), sampler, tiling, offset,
            alpha, Math.Max(material.AlphaCutoff, .001f));
    }

    private void DisposeLightingBuffers()
    {
        foreach (var buffers in _cameraBuffers.Values) DisposeCameraBuffers(buffers);
        _cameraBuffers.Clear();
        _depthSource?.Dispose(); _ssaoSource?.Dispose(); _blurSource?.Dispose(); _hdrSource?.Dispose();
        _lightingDepth?.Dispose(); _aoRaw?.Dispose(); _aoBlur?.Dispose(); _aoFinal?.Dispose();
        DisposeShadows();
    }
}
