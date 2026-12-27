using System.Numerics;
using Silk.NET.OpenGL;
using Vecxy.Assets;

namespace Vecxy.Rendering;

public sealed partial class RenderingModule
{
    private uint _shadowFramebuffer, _shadowTexture;
    private int _shadowResolution, _shadowLayers;
    private readonly List<ShadowMap> _shadowMaps = [];
    private readonly Vector2[] _pointShadowDepth = new Vector2[MaxPointLights];
    private readonly HashSet<Shader> _shadowBoundShaders = [];
    private readonly record struct ShadowMap(Matrix4x4 Matrix, int Type, int Light, int Face);
    private static readonly Vector3[] CubeDirections = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
    private static readonly Vector3[] CubeUps = [-Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitY, -Vector3.UnitY];

    private void RenderShadowMaps(Camera camera, SceneLighting lighting, ShadowSettings settings)
    {
        _shadowMaps.Clear();
        Array.Fill(_pointShadowSlots, -1);
        var pointSlot = 0;
        _shadowBoundShaders.Clear();
        if (!settings.Enabled || Wireframe) return;
        var candidates = new List<(int Type, int Index, float Score)>();
        var eye = camera.Transform.WorldPosition;
        for (var i = 0; i < lighting.DirectionalLights.Length; i++)
            if (lighting.DirectionalLights[i].Intensity > 0) candidates.Add((0, i, float.MaxValue));
        for (var i = 0; i < lighting.PointLights.Length; i++)
        {
            var light = lighting.PointLights[i];
            var d = Vector3.Distance(eye, light.Position);
            if (light.Intensity > 0 && d < settings.Distance + light.Range)
                candidates.Add((1, i, light.Intensity / Math.Max(1, d * d)));
        }
        for (var i = 0; i < lighting.SpotLights.Length; i++)
        {
            var light = lighting.SpotLights[i];
            var d = Vector3.Distance(eye, light.Position);
            if (light.Intensity > 0 && d < settings.Distance + light.Range)
                candidates.Add((2, i, light.Intensity / Math.Max(1, d * d)));
        }
        candidates.Sort(static (a, b) => { var score = b.Score.CompareTo(a.Score); return score != 0 ? score : a.Type != b.Type ? a.Type.CompareTo(b.Type) : a.Index.CompareTo(b.Index); });
        foreach (var candidate in candidates.Take(settings.MaxLights).OrderBy(c => c.Type).ThenBy(c => c.Index))
        {
            if (candidate.Type == 0)
            {
                var direction = lighting.DirectionalLights[candidate.Index].Direction;
                var radius = settings.Distance;
                var center = eye;
                var up = Math.Abs(direction.Y) > .95f ? Vector3.UnitZ : Vector3.UnitY;
                var view = Matrix4x4.CreateLookAt(center - direction * radius, center, up);
                // Snap the light-space center to texels to keep shadows stable while walking.
                var unitsPerTexel = 2 * radius / settings.Resolution;
                view.M41 = MathF.Round(view.M41 / unitsPerTexel) * unitsPerTexel;
                view.M42 = MathF.Round(view.M42 / unitsPerTexel) * unitsPerTexel;
                _shadowMaps.Add(new(view * OrthographicGl(radius, .05f, radius * 2), 0, candidate.Index, 0));
            }
            else if (candidate.Type == 1)
            {
                _pointShadowSlots[candidate.Index] = pointSlot++;
                var light = lighting.PointLights[candidate.Index];
                var far = Math.Max(.1f, light.Range > 0 ? light.Range : settings.Distance);
                var projection = PerspectiveGl(MathF.PI / 2, .05f, far);
                _pointShadowDepth[candidate.Index] = new Vector2(far / (far - .05f), far * .05f / (far - .05f));
                for (var face = 0; face < 6; face++)
                    _shadowMaps.Add(new(Matrix4x4.CreateLookAt(light.Position, light.Position + CubeDirections[face], CubeUps[face]) * projection, 1, candidate.Index, face));
            }
            else
            {
                var light = lighting.SpotLights[candidate.Index];
                var up = Math.Abs(light.Direction.Y) > .95f ? Vector3.UnitZ : Vector3.UnitY;
                var view = Matrix4x4.CreateLookAt(light.Position, light.Position + light.Direction, up);
                var projection = PerspectiveGl(Math.Clamp(2 * MathF.Acos(light.OuterConeCos), .01f, MathF.PI - .01f), .05f,
                    Math.Max(.1f, light.Range > 0 ? light.Range : settings.Distance));
                _shadowMaps.Add(new(view * projection, 2, candidate.Index, 0));
            }
        }
        if (_shadowMaps.Count == 0) return;
        EnsureShadowStorage(settings.Resolution, _shadowMaps.Count);
        _shadowCache!.Points?.SetFilter(device, settings.Softness is >= .75f and <= 1.5f);
        _depthSource ??= assets.Load<ShaderAsset>("Shaders/LightingDepth.glsl");
        var shader = shaders.Get(_depthSource);
        var gl = device.GL;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _shadowFramebuffer);
        gl.Viewport(0, 0, (uint)settings.Resolution, (uint)settings.Resolution);
        gl.Enable(EnableCap.DepthTest);
        gl.DepthFunc(DepthFunction.Less);
        gl.DepthMask(true);
        gl.Disable(EnableCap.Blend);
        // Two-sided casters support thin walls and alpha cutouts without front-face culling leaks.
        gl.Disable(EnableCap.CullFace);
        gl.ColorMask(false, false, false, false);
        try
        {
            for (var layer = 0; layer < _shadowMaps.Count; layer++)
            {
                UpdateShadowLayer(layer, shader);
                SyncPointShadowFace(layer);
            }
        }
        finally { gl.ColorMask(true, true, true, true); }
        BindPointShadows();
    }

    private unsafe void EnsureShadowStorage(int resolution, int layers)
    {
        if (_shadowResolution == resolution && _shadowLayers == layers && _shadowTexture != 0) return;
        DisposeShadows();
        var gl = device.GL;
        _shadowFramebuffer = gl.GenFramebuffer();
        _shadowTexture = gl.GenTexture();
        gl.ActiveTexture(TextureUnit.Texture15);
        gl.BindTexture(TextureTarget.Texture2DArray, _shadowTexture);
        gl.TexImage3D(TextureTarget.Texture2DArray, 0, InternalFormat.DepthComponent24,
            (uint)resolution, (uint)resolution, (uint)layers, 0, PixelFormat.DepthComponent, PixelType.UnsignedInt, null);
        gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _shadowFramebuffer);
        gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, _shadowTexture, 0, 0);
        gl.DrawBuffer(DrawBufferMode.None);
        gl.ReadBuffer(ReadBufferMode.None);
        var status = gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != GLEnum.FramebufferComplete) throw new InvalidOperationException($"Shadow framebuffer is incomplete: {status}.");
        _shadowResolution = resolution;
        _shadowLayers = layers;
        _shadowCache = new ShadowCache();
        _shadowCache.Create(device, resolution, layers);
        if (_nativePointShadows)
        {
            _shadowCache.Points = new PointShadowTextures();
            _shadowCache.Points.Create(device, resolution, layers);
        }
    }

    private void BindShadows(Shader shader, ShadowSettings settings)
    {
        shader.Set("uShadowCount", _shadowMaps.Count);
        if (_shadowMaps.Count == 0) return;
        var gl = device.GL;
        gl.ActiveTexture(TextureUnit.Texture15);
        gl.BindSampler(15, 0);
        gl.BindTexture(TextureTarget.Texture2DArray, _shadowTexture);
        if (!_shadowBoundShaders.Add(shader)) return;
        for (var i = 0; i < _pointShadowSlots.Length; i++) shader.Set($"uPointShadowSlots[{i}]", _pointShadowSlots[i]);
        shader.Set("uShadowTexture", 15);
        for (var i = 0; i < _pointShadowDepth.Length; i++) shader.Set($"uPointShadowDepth[{i}]", _pointShadowDepth[i]);
        shader.Set("uShadowSoftness", settings.Softness);
        shader.Set("uShadowBias", settings.Bias);
        shader.Set("uShadowNormalBias", settings.NormalBias);
        shader.Set("uShadowDistance", settings.Distance);
        for (var i = 0; i < MaxDirectionalLights; i++) shader.Set($"uDirectionalShadowMap[{i}]", -1);
        for (var i = 0; i < MaxPointLights; i++) shader.Set($"uPointShadowMap[{i}]", -1);
        for (var i = 0; i < MaxSpotLights; i++) shader.Set($"uSpotShadowMap[{i}]", -1);
        for (var i = 0; i < _shadowMaps.Count; i++)
        {
            var map = _shadowMaps[i];
            // Point faces project analytically. Keep matrix indices independent of depth layers.
            if (map.Type != 1)
            {
                int index = map.Type == 0 ? map.Light : MaxDirectionalLights + map.Light;
                shader.Set($"uShadowMatrices[{index}]", map.Matrix);
            }
            if (map.Face == 0)
            {
                var prefix = map.Type == 0 ? "uDirectionalShadowMap" : map.Type == 1 ? "uPointShadowMap" : "uSpotShadowMap";
                shader.Set($"{prefix}[{map.Light}]", i);
            }
        }
    }

    private static Matrix4x4 PerspectiveGl(float fov, float near, float far)
    {
        var y = 1 / MathF.Tan(fov / 2);
        return new(y, 0, 0, 0, 0, y, 0, 0, 0, 0, (far + near) / (near - far), -1, 0, 0, 2 * far * near / (near - far), 0);
    }

    private static Matrix4x4 OrthographicGl(float radius, float near, float far) =>
        new(1 / radius, 0, 0, 0, 0, 1 / radius, 0, 0, 0, 0, -2 / (far - near), 0, 0, 0, -(far + near) / (far - near), 1);

    private void DisposeShadows()
    {
        _shadowCache?.Dispose(device);
        _shadowCache = null;
        if (_shadowTexture != 0) device.GL.DeleteTexture(_shadowTexture);
        if (_shadowFramebuffer != 0) device.GL.DeleteFramebuffer(_shadowFramebuffer);
        _shadowTexture = _shadowFramebuffer = 0;
        _shadowResolution = _shadowLayers = 0;
    }
}
