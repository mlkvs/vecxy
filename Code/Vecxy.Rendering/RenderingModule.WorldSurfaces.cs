using System.Numerics;
using Silk.NET.OpenGL;
using Vecxy.Assets;
using Vecxy.Scene;

namespace Vecxy.Rendering;

public sealed partial class RenderingModule
{
    private readonly List<Action<RenderWorldContext, ICollection<WorldRenderSurface>>> _worldSurfaceCollectors = [];
    private readonly List<WorldRenderSurface> _worldSurfaces = [];
    private readonly List<(float Distance, int Order, MeshRenderer? Mesh, WorldRenderSurface? Surface)> _transparentWorld = [];
    private SceneRenderTarget? _worldPostMask;
    private AssetRef<ShaderAsset>? _worldPreserveSource;
    private bool _worldPostMaskActive, _drawingWorldMask;

    public void RegisterWorldSurfaces(Action<RenderWorldContext, ICollection<WorldRenderSurface>> collect)
    {
        ArgumentNullException.ThrowIfNull(collect);
        if (!_worldSurfaceCollectors.Contains(collect)) _worldSurfaceCollectors.Add(collect);
    }

    public void UnregisterWorldSurfaces(Action<RenderWorldContext, ICollection<WorldRenderSurface>> collect)
        => _worldSurfaceCollectors.Remove(collect);

    private void DrawWorldSurfaces(SceneInstance scene, Camera camera, Matrix4x4 projection,
        SceneLighting lighting, SceneRenderTarget target)
    {
        _worldSurfaces.Clear();
        var context = new RenderWorldContext(scene, camera, projection, target.Width, target.Height);
        foreach (var collect in _worldSurfaceCollectors) collect(context, _worldSurfaces);
        _worldPostMaskActive = _worldSurfaces.Any(surface => surface.IgnorePostProcessing);
        var gl = device.GL;
        if (_worldPostMaskActive)
        {
            _worldPostMask ??= new SceneRenderTarget(device, depthBuffer: false);
            _worldPostMask.EnsureSize(target.Width, target.Height);
            _worldPostMask.BindDepthFrom(target);
            gl.ClearColor(0, 0, 0, 0);
            gl.Clear(ClearBufferMask.ColorBufferBit);
            target.Bind(device);
        }

        // UI and translucent meshes share one back-to-front ordering. In particular,
        // glass behind a canvas must not cover it, while glass in front must blend over it.
        _transparentWorld.Clear();
        var position = camera.Transform.WorldPosition;
        foreach (var mesh in _meshRenderers)
            if (GetEffectiveRenderPhase(mesh) == ERenderPhase.Transparent && VisibleForCamera(mesh, projection))
                _transparentWorld.Add((Vector3.DistanceSquared(Vector3.Transform(mesh.Mesh.BoundsCenter, mesh.Transform.WorldMatrix), position),
                    _transparentWorld.Count, mesh, null));
        foreach (var surface in _worldSurfaces)
            _transparentWorld.Add((Vector3.DistanceSquared(surface.Center, position), _transparentWorld.Count, null, surface));
        _transparentWorld.Sort(static (a, b) =>
        {
            var distance = b.Distance.CompareTo(a.Distance);
            return distance != 0 ? distance : a.Order.CompareTo(b.Order);
        });
        foreach (var item in _transparentWorld)
        {
            gl.Enable(EnableCap.DepthTest);
            gl.DepthFunc(DepthFunction.Less);
            if (item.Surface is { } surface) surface.Draw(false);
            else Draw(item.Mesh!, camera, projection, lighting);
            if (!_worldPostMaskActive) continue;

            _worldPostMask!.BindDepthFrom(target);
            gl.ColorMask(false, false, false, true);
            _drawingWorldMask = true;
            try
            {
                // Sharp canvases add coverage, ordinary canvases and meshes attenuate
                // it by their actual fragment alpha. Cutouts keep their shader discard.
                if (item.Surface is { } maskSurface) maskSurface.Draw(true);
                else Draw(item.Mesh!, camera, projection, lighting);
            }
            finally
            {
                _drawingWorldMask = false;
                gl.ColorMask(true, true, true, true);
                gl.Disable(EnableCap.Blend);
                gl.DepthMask(true);
                target.Bind(device);
            }
        }
    }

    private void MaskViewModels(Camera camera, Matrix4x4 projection, SceneLighting lighting, SceneRenderTarget target)
    {
        if (!_worldPostMaskActive || _viewModelRenderers.Count == 0) return;
        var gl = device.GL;
        _worldPostMask!.BindDepthFrom(target, viewModel: true);
        gl.Enable(EnableCap.DepthTest);
        gl.DepthFunc(DepthFunction.Lequal);
        gl.ColorMask(false, false, false, true);
        _drawingWorldMask = _drawingViewModel = true;
        try
        {
            DrawOpaqueMeshes(_viewModelRenderers, camera, projection, lighting);
            DrawTransparentMeshes(_viewModelRenderers, camera, projection, lighting);
        }
        finally
        {
            _drawingWorldMask = _drawingViewModel = false;
            gl.ColorMask(true, true, true, true);
            gl.DepthMask(true);
            gl.DepthFunc(DepthFunction.Less);
            gl.Disable(EnableCap.Blend);
            target.Bind(device);
        }
    }

    private void PreserveWorldSurfaces(SceneRenderTarget input, IRenderTarget output)
    {
        if (!_worldPostMaskActive) return;
        _worldPreserveSource ??= assets.Load<ShaderAsset>("Shaders/PostProcessing/PreserveWorld.glsl");
        var shader = shaders.Get(_worldPreserveSource);
        output.Bind(device);
        var gl = device.GL;
        gl.Disable(EnableCap.DepthTest);
        gl.DepthMask(false);
        gl.Enable(EnableCap.Blend);
        gl.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha,
            BlendingFactor.Zero, BlendingFactor.One);
        shader.Bind();
        input.BindColorTexture(0);
        _worldPostMask!.BindColorTexture(1);
        shader.Set("uSceneTexture", 0);
        shader.Set("uCoverageTexture", 1);
        shader.Set("uTransform", Matrix4x4.CreateScale(2, 2, 1));
        _fullscreenQuad!.Draw();
        statistics.RecordDraw();
        gl.Disable(EnableCap.Blend);
        gl.DepthMask(true);
    }
}
