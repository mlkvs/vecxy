using System.Numerics;
using System.Diagnostics.CodeAnalysis;
using Autofac;
using Silk.NET.OpenGL;
using Vecxy.Assets;
using Vecxy.Diagnostics;
using Vecxy.Kernel;
using Vecxy.Scene;

namespace Vecxy.Rendering;

public interface IRenderer
{
    RenderingStatistics Statistics { get; }
    bool Wireframe { get; set; }
    bool ScenePresentationEnabled { get; set; }
    nint SceneTextureId { get; }
    int GameOutputWidth { get; }
    int GameOutputHeight { get; }

    GameView CreateGameView(
        IRenderTarget? target = null);

    SceneRenderTarget CreateRenderTexture(int width, int height);

    void DestroyGameView(GameView view);
    void SetSceneViewportSize(int width, int height);
    void SetSceneViewportScreenRect(Rect? screenRect);
    Vector2 ScreenToGameOutput(Vector2 screenPosition);
    bool TryCreateCameraRay(
        Vector2 screenPosition,
        out CameraRay ray);

    Mesh CreateQuad();
    Mesh CreatePlane();
    Mesh CreateModelMesh(ModelPrimitive source, IReadOnlyList<uint> indices, string? name = null);
    void PreloadTexture(AssetRef<TextureAsset> texture);
}

public interface IMeshResolver
{
    IReadOnlyList<Mesh> GetMeshes(Model model, int meshIndex);
}

public interface ITextureResolver
{
    Texture Resolve(AssetRef<TextureAsset> texture);
    Texture Resolve(TextureAsset texture);
}

public interface IGraphicsDeviceProvider
{
    GraphicsDevice GraphicsDevice { get; }
}

public interface ISceneInstantiator
{
    SceneObject InstantiateModel(
        SceneInstance sceneInstance,
        Model model,
        string? name = null,
        Material? fallbackMaterial = null);
}

public interface IRenderOverlayStage
{
    void RegisterGameOverlay(Action<RenderOverlayContext> draw);
    void UnregisterGameOverlay(Action<RenderOverlayContext> draw);
    void RegisterOverlay(Action draw);
    void UnregisterOverlay(Action draw);
}

public readonly record struct RenderOverlayContext(int Width, int Height);

public readonly record struct CameraRay(
    Vector2 OutputPosition,
    Vector3 Origin,
    Vector3 Direction,
    float MaxDistance);

public sealed partial class RenderingModule(
    IAssetsManager assets,
    IWindow window,
    GraphicsDevice device,
    BackbufferRenderTarget backbuffer,
    ShaderLibrary shaders,
    MaterialLibrary materials,
    TextureLibrary textures,
    MeshLibrary meshes,
    RenderingStatistics statistics,
    ISceneManager scenes)
    :
        IModule,
        IModule.IUpdatable,
        IModule.IRenderable,
        IRenderer,
        IMeshResolver,
        ITextureResolver,
        IGraphicsDeviceProvider,
        ISceneInstantiator,
        IRenderOverlayStage,
        IRenderWorldStage
{
    private const int MaxPointLights = 8;
    private const int MaxSpotLights = 8;
    private const int MaxDirectionalLights = 4;

    public sealed class Definition :
        AModuleDefinition<RenderingModule>
    {
        protected override IReadOnlyList<Type> Exports =>
            [
                typeof(IRenderer),
                typeof(IMeshResolver),
                typeof(ITextureResolver),
                typeof(IGraphicsDeviceProvider),
                typeof(ISceneInstantiator),
                typeof(IRenderOverlayStage),
                typeof(IRenderWorldStage)
            ];

        protected override void RegisterModule(
            ContainerBuilder builder)
        {
            
            builder
                .RegisterType<RenderingModule>()
                .AsSelf()
                .SingleInstance();

            builder
                .RegisterType<GraphicsDevice>()
                .AsSelf()
                .SingleInstance();

            builder
                .RegisterType<BackbufferRenderTarget>()
                .AsSelf()
                .SingleInstance();

            builder
                .RegisterType<ShaderCompiler>()
                .AsSelf()
                .SingleInstance();

            builder
                .RegisterType<ShaderLibrary>()
                .AsSelf()
                .SingleInstance();

            builder
                .RegisterType<TextureLibrary>()
                .AsSelf()
                .SingleInstance();

            builder
                .RegisterType<MaterialLibrary>()
                .AsSelf()
                .SingleInstance();

            builder
                .RegisterType<MeshLibrary>()
                .AsSelf()
                .SingleInstance();

            builder
                .RegisterType<RenderingStatistics>()
                .AsSelf()
                .SingleInstance();
        }
    }

    private readonly List<Action<RenderOverlayContext>> _gameOverlayCallbacks = [];
    private readonly List<Action<RenderWorldContext>> _worldCallbacks = [];
    private readonly List<Action<RenderWorldContext>> _afterPostWorldCallbacks = [];
    private readonly List<Action> _overlayCallbacks = [];
    private readonly List<GameView> _views = [];
    private readonly HashSet<IRenderTarget> _presentedTargets = [];
    private readonly List<Camera> _activeCameras = [];
    private readonly List<MeshRenderer> _meshRenderers = [];
    private readonly List<MeshRenderer> _viewModelRenderers = [];
    private readonly List<Decal> _decals = [];
    private readonly List<SpriteRenderer> _spriteRenderers = [];
    private AssetRef<ShaderAsset>? _litShader;
    private AssetRef<ShaderAsset>? _spriteShader;
    private AssetRef<ShaderAsset>? _skyboxShader;
    private AssetRef<ShaderAsset>? _copyPostShader;
    private SceneRenderTarget? _sceneTarget;
    private OutlineRenderer? _outlineRenderer;
    private SceneRenderTarget? _postProcessTargetA;
    private SceneRenderTarget? _postProcessTargetB;
    private SceneRenderTarget? _presentedSceneTarget;
    private Mesh? _fullscreenQuad;
    private Mesh? _skyboxCube;
    private SkyboxRuntime? _skybox;
    private bool _skyboxUnavailable;
    private float _time;
    private RenderProfiler? _profiler;
    public float? FixedRenderTime { get; set; }
    private int _sceneViewportWidth;
    private int _sceneViewportHeight;
    private Rect? _sceneViewportScreenRect;

    public RenderingStatistics Statistics => statistics;
    public GraphicsDevice GraphicsDevice => device;
    public bool Wireframe { get; set; }
    public bool ScenePresentationEnabled { get; set; } = true;
    public nint SceneTextureId =>
        _presentedSceneTarget is null
            ? 0
            : (nint)_presentedSceneTarget.ColorTexture.Handle;
    public int GameOutputWidth => _sceneViewportWidth > 0
        ? _sceneViewportWidth
        : Math.Max(1, backbuffer.Width);
    public int GameOutputHeight => _sceneViewportHeight > 0
        ? _sceneViewportHeight
        : Math.Max(1, backbuffer.Height);

    public void OnInitialize()
    {
        if (Environment.GetEnvironmentVariable("VECXY_RENDER_PROFILE") == "1") _profiler = new RenderProfiler(device);
        _litShader = assets.Load<ShaderAsset>("Shaders/Lit.glsl");
        _spriteShader = assets.Load<ShaderAsset>("Shaders/Sprite.glsl");
        _copyPostShader = assets.Load<ShaderAsset>("Shaders/PostProcessing/Copy.glsl");
        _sceneTarget = new SceneRenderTarget(device, sampleDepth: true, hdr: true);
        _postProcessTargetA = new SceneRenderTarget(device, hdr: true);
        _postProcessTargetB = new SceneRenderTarget(device, hdr: true);
        _fullscreenQuad = CreateQuad();
        device.GL.Enable(EnableCap.DepthTest);
        device.GL.DepthFunc(DepthFunction.Less);
    }

    public void OnUpdate(float deltaTime)
    {
        var activeViews = 0;
        foreach (var view in _views)
            if (view.Enabled)
                activeViews++;
        activeViews += CountActiveCameras();

        statistics.BeginFrame(
            deltaTime,
            activeViews);
        _time = FixedRenderTime ?? (_time + deltaTime);
    }

    public void OnRender()
    {
#if !ANDROID
        device.GL.PolygonMode(
            TriangleFace.FrontAndBack,
            Wireframe ? PolygonMode.Line : PolygonMode.Fill);
#endif

        var presentedTargets = _presentedTargets;
        presentedTargets.Clear();
        var renderSceneToViewport =
            _sceneViewportWidth > 0 &&
            _sceneViewportHeight > 0;
        var gameOutputWidth = renderSceneToViewport
            ? _sceneViewportWidth
            : backbuffer.Width;
        var gameOutputHeight = renderSceneToViewport
            ? _sceneViewportHeight
            : backbuffer.Height;

        _sceneTarget ??= new SceneRenderTarget(device, sampleDepth: true, hdr: true);
        _sceneTarget.EnsureSize(gameOutputWidth, gameOutputHeight);
        _presentedSceneTarget = null;

        var renderedGameOutputView = RenderSubmittedViews(
            presentedTargets,
            out var gameOutputClearColor);

        RenderOffscreenCameras(presentedTargets);

        var renderedScene =
            ScenePresentationEnabled && RenderActiveScene();
        if (renderedScene)
            presentedTargets.Add(backbuffer);

        if (!renderedScene &&
            renderedGameOutputView &&
            ScenePresentationEnabled)
        {
            PresentGameOutputView(
                gameOutputClearColor,
                renderSceneToViewport);

            if (!renderSceneToViewport)
                presentedTargets.Add(backbuffer);
        }

        backbuffer.Bind(device);
        device.GL.Disable(EnableCap.DepthTest);
        if (renderSceneToViewport || !presentedTargets.Contains(backbuffer))
        {
            device.GL.ClearColor(0.0f, 0.0f, 0.0f, 1.0f);
            device.GL.Clear(ClearBufferMask.ColorBufferBit);
        }

        if (renderSceneToViewport && _presentedSceneTarget is not null)
        {
            _presentedSceneTarget.Bind(device);
            DrawGameOverlays(
                _presentedSceneTarget.Width,
                _presentedSceneTarget.Height);
            backbuffer.Bind(device);
        }
        else
        {
            DrawGameOverlays(
                Math.Max(1, backbuffer.Width),
                Math.Max(1, backbuffer.Height));
        }

        for (var index = 0; index < _overlayCallbacks.Count; index++)
            _overlayCallbacks[index]();

        presentedTargets.Add(backbuffer);

        foreach (var target in presentedTargets)
            target.Present();
        _profiler?.Frame();
    }

    public GameView CreateGameView(
        IRenderTarget? target = null)
    {
        var usesGameOutputTarget = target is null;
        if (usesGameOutputTarget)
        {
            _sceneTarget ??= new SceneRenderTarget(device, sampleDepth: true, hdr: true);
            _sceneTarget.EnsureSize(
                Math.Max(1, backbuffer.Width),
                Math.Max(1, backbuffer.Height));
        }

        var view = new GameView(
            target ?? _sceneTarget!,
            usesGameOutputTarget);
        _views.Add(view);
        return view;
    }

    public SceneRenderTarget CreateRenderTexture(int width, int height)
    {
        var target = new SceneRenderTarget(device);
        target.EnsureSize(width, height);
        return target;
    }

    public void DestroyGameView(GameView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        _views.Remove(view);
        view.Clear();
    }

    public void SetSceneViewportSize(int width, int height)
    {
        _sceneViewportWidth = Math.Max(0, width);
        _sceneViewportHeight = Math.Max(0, height);
    }

    public void SetSceneViewportScreenRect(Rect? screenRect)
    {
        _sceneViewportScreenRect = screenRect is { Width: > 0.0f, Height: > 0.0f }
            ? screenRect
            : null;
    }

    public Vector2 ScreenToGameOutput(Vector2 screenPosition)
    {
        if (_sceneViewportScreenRect is not { } screenRect ||
            _sceneViewportWidth <= 0 ||
            _sceneViewportHeight <= 0)
        {
            return window.ClientToFramebuffer(screenPosition);
        }

        return new Vector2(
            (screenPosition.X - screenRect.X) / screenRect.Width *
            _sceneViewportWidth,
            (screenPosition.Y - screenRect.Y) / screenRect.Height *
            _sceneViewportHeight);
    }

    public bool TryCreateCameraRay(
        Vector2 screenPosition,
        out CameraRay ray)
    {
        ray = default;

        if (_sceneViewportScreenRect is { } screenRect &&
            (screenPosition.X < screenRect.Left ||
             screenPosition.X > screenRect.Right ||
             screenPosition.Y < screenRect.Top ||
             screenPosition.Y > screenRect.Bottom))
        {
            return false;
        }

        var camera = FindActiveCamera();
        if (camera is null)
            return false;

        var width = Math.Max(1, GameOutputWidth);
        var height = Math.Max(1, GameOutputHeight);
        var output = ScreenToGameOutput(screenPosition);
        if (output.X < 0.0f || output.X > width ||
            output.Y < 0.0f || output.Y > height)
        {
            return false;
        }

        var aspectRatio = width / (float)height;
        var viewProjection =
            camera.ViewMatrix *
            camera.GetProjectionMatrix(aspectRatio);
        if (!Matrix4x4.Invert(viewProjection, out var inverse))
            return false;

        var normalizedX = output.X / width * 2.0f - 1.0f;
        var normalizedY = 1.0f - output.Y / height * 2.0f;
        var near = Unproject(
            new Vector4(normalizedX, normalizedY, -1.0f, 1.0f),
            inverse);
        var far = Unproject(
            new Vector4(normalizedX, normalizedY, 1.0f, 1.0f),
            inverse);
        var delta = far - near;
        var distance = delta.Length();
        if (distance <= float.Epsilon ||
            !float.IsFinite(distance))
        {
            return false;
        }

        ray = new CameraRay(
            output,
            near,
            delta / distance,
            distance);
        return true;
    }

    private static Vector3 Unproject(
        Vector4 clipPosition,
        Matrix4x4 inverseViewProjection)
    {
        var world = Vector4.Transform(
            clipPosition,
            inverseViewProjection);
        if (Math.Abs(world.W) <= float.Epsilon)
            return new Vector3(world.X, world.Y, world.Z);

        return new Vector3(world.X, world.Y, world.Z) / world.W;
    }

    public void RegisterWorld(Action<RenderWorldContext> draw, bool afterPostProcessing = false)
    {
        ArgumentNullException.ThrowIfNull(draw);
        var callbacks = afterPostProcessing ? _afterPostWorldCallbacks : _worldCallbacks;
        if (!callbacks.Contains(draw)) callbacks.Add(draw);
    }

    public void UnregisterWorld(Action<RenderWorldContext> draw, bool afterPostProcessing = false)
        => (afterPostProcessing ? _afterPostWorldCallbacks : _worldCallbacks).Remove(draw);

    private void DrawWorld(RenderWorldContext context)
    {
        var callbacks = context.AfterPostProcessing ? _afterPostWorldCallbacks : _worldCallbacks;
        foreach (var draw in callbacks) draw(context);
    }

    public void RegisterOverlay(Action draw)
    {
        ArgumentNullException.ThrowIfNull(draw);

        if (!_overlayCallbacks.Contains(draw))
            _overlayCallbacks.Add(draw);
    }

    public void RegisterGameOverlay(Action<RenderOverlayContext> draw)
    {
        ArgumentNullException.ThrowIfNull(draw);

        if (!_gameOverlayCallbacks.Contains(draw))
            _gameOverlayCallbacks.Add(draw);
    }

    public void UnregisterGameOverlay(Action<RenderOverlayContext> draw)
    {
        ArgumentNullException.ThrowIfNull(draw);
        _gameOverlayCallbacks.Remove(draw);
    }

    private void DrawGameOverlays(int width, int height)
    {
        var context = new RenderOverlayContext(width, height);
        for (var index = 0; index < _gameOverlayCallbacks.Count; index++)
            _gameOverlayCallbacks[index](context);
    }

    public void UnregisterOverlay(Action draw)
    {
        ArgumentNullException.ThrowIfNull(draw);
        _overlayCallbacks.Remove(draw);
    }

    public Mesh CreateQuad()
    {
        ReadOnlySpan<float> vertices =
        [
            -0.5f,  0.5f, 0.0f, 1.0f,
            -0.5f, -0.5f, 0.0f, 0.0f,
             0.5f, -0.5f, 1.0f, 0.0f,
             0.5f,  0.5f, 1.0f, 1.0f
        ];

        ReadOnlySpan<uint> indices =
            [0, 1, 2, 2, 3, 0];

        return new Mesh(
            device,
            vertices,
            indices,
            4,
            new Vector3(-0.5f, -0.5f, 0.0f),
            new Vector3(0.5f, 0.5f, 0.0f),
            "Fullscreen Quad",
            new VertexAttribute(0, 2, 0),
            new VertexAttribute(1, 2, 2));
    }

    public Mesh CreatePlane()
    {
        ReadOnlySpan<float> vertices =
        [
            -0.5f, 0.0f, -0.5f, 0.0f, 1.0f, 0.0f, 0.0f, 0.0f,
            -0.5f, 0.0f,  0.5f, 0.0f, 1.0f, 0.0f, 0.0f, 1.0f,
             0.5f, 0.0f,  0.5f, 0.0f, 1.0f, 0.0f, 1.0f, 1.0f,
             0.5f, 0.0f, -0.5f, 0.0f, 1.0f, 0.0f, 1.0f, 0.0f
        ];

        ReadOnlySpan<uint> indices =
            [0, 1, 2, 2, 3, 0];

        return new Mesh(
            device,
            vertices,
            indices,
            8,
            new Vector3(-0.5f, 0.0f, -0.5f),
            new Vector3(0.5f, 0.0f, 0.5f),
            "Plane",
            new VertexAttribute(0, 3, 0),
            new VertexAttribute(1, 3, 3),
            new VertexAttribute(2, 2, 6));
    }

    public Mesh CreateModelMesh(ModelPrimitive source, IReadOnlyList<uint> indices, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(indices);
        if (indices.Count == 0 || indices.Count % 3 != 0 || indices.Any(index => index >= source.Vertices.Count))
            throw new ArgumentException("Expected complete triangles referencing the source vertices.", nameof(indices));

        return meshes.CreatePrimitiveMesh(source, indices, name);
    }

    public Texture Resolve(AssetRef<TextureAsset> texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        return textures.Get(texture);
    }

    public void PreloadTexture(AssetRef<TextureAsset> texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        _ = textures.Get(texture);
    }

    public Texture Resolve(TextureAsset texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        return textures.Get(texture);
    }

    private Mesh CreateSkyboxCube()
    {
        ReadOnlySpan<float> vertices =
        [
            -1.0f,  1.0f, -1.0f,
            -1.0f, -1.0f, -1.0f,
             1.0f, -1.0f, -1.0f,
             1.0f,  1.0f, -1.0f,
            -1.0f,  1.0f,  1.0f,
            -1.0f, -1.0f,  1.0f,
             1.0f, -1.0f,  1.0f,
             1.0f,  1.0f,  1.0f
        ];

        ReadOnlySpan<uint> indices =
        [
            0, 1, 2, 2, 3, 0,
            3, 2, 6, 6, 7, 3,
            7, 6, 5, 5, 4, 7,
            4, 5, 1, 1, 0, 4,
            4, 0, 3, 3, 7, 4,
            1, 5, 6, 6, 2, 1
        ];

        return new Mesh(
            device,
            vertices,
            indices,
            3,
            new Vector3(-1.0f),
            new Vector3(1.0f),
            "Skybox Cube",
            new VertexAttribute(0, 3, 0));
    }

    public SceneObject InstantiateModel(
        Vecxy.Scene.SceneInstance sceneInstance,
        Model model,
        string? name = null,
        Material? fallbackMaterial = null)
    {
        ArgumentNullException.ThrowIfNull(sceneInstance);
        ArgumentNullException.ThrowIfNull(model);
        var rootName = string.IsNullOrWhiteSpace(name)
            ? Path.GetFileNameWithoutExtension(
                model.Source.Metadata.Path)
            : name;
        var root = sceneInstance.CreateObject(rootName);

        try
        {
            var nodeObjects = new SceneObject?[model.Nodes.Count];
            BuildModelHierarchy(
                root,
                model,
                fallbackMaterial,
                nodeObjects);
            root.AddComponent(new ModelInstance(model, nodeObjects));
            return root;
        }
        catch
        {
            root.Destroy();
            throw;
        }
    }

    public IReadOnlyList<Mesh> GetMeshes(Model model, int meshIndex)
    {
        ArgumentNullException.ThrowIfNull(model);
        return meshes.Get(model, meshIndex);
    }

    internal void BuildModelHierarchy(
        SceneObject root,
        Model model,
        Material? fallbackMaterial,
        SceneObject?[] nodeObjects)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(model);

        foreach (var rootNode in model.RootNodes)
        {
            SpawnNode(
                root.SceneInstance,
                root,
                model,
                fallbackMaterial,
                rootNode,
                nodeObjects);
        }
    }

    private void SpawnNode(
        Vecxy.Scene.SceneInstance sceneInstance,
        SceneObject parent,
        Model model,
        Material? fallbackMaterial,
        int nodeIndex,
        SceneObject?[] nodeObjects)
    {
        var node = model.Nodes[nodeIndex];
        var sceneObject = sceneInstance.CreateObject(node.Name);
        nodeObjects[nodeIndex] = sceneObject;
        sceneObject.SetParent(
            parent,
            worldPositionStays: false);
        sceneObject.Transform.LocalMatrix =
            node.LocalTransform;

        if (node.MeshIndex is { } meshIndex)
        {
            ValidateSkinBinding(model, node, meshIndex);
            var primitiveMeshes =
                meshes.Get(model, meshIndex);

            if (primitiveMeshes.Count == 1)
            {
                var renderer = CreateMeshRenderer(sceneObject, model, node, nodeIndex);
                renderer.SetMesh(
                    primitiveMeshes[0],
                    ResolveMaterial(
                        model,
                        meshIndex,
                        0,
                        fallbackMaterial));
            }
            else
            {
                for (var primitiveIndex = 0;
                     primitiveIndex < primitiveMeshes.Count;
                     primitiveIndex++)
                {
                    var primitiveObject =
                        sceneInstance.CreateObject(
                            $"{node.Name} Primitive {primitiveIndex}");
                    primitiveObject.SetParent(
                        sceneObject,
                        worldPositionStays: false);

                    var renderer = CreateMeshRenderer(primitiveObject, model, node, nodeIndex);
                    renderer.SetMesh(
                        primitiveMeshes[primitiveIndex],
                        ResolveMaterial(
                            model,
                            meshIndex,
                            primitiveIndex,
                            fallbackMaterial));
                }
            }
        }

        if (node.LightIndex is { } lightIndex)
        {
            var light = model.Lights[lightIndex];

            switch (light.Kind)
            {
                case EModelLightKind.Directional:
                {
                    var directionalLight =
                        sceneObject.AddComponent<DirectionalLight>();
                    directionalLight.Color = light.Color;
                    directionalLight.Intensity = light.Intensity;
                    break;
                }

                case EModelLightKind.Point:
                {
                    var pointLight =
                        sceneObject.AddComponent<PointLight>();
                    pointLight.Color = light.Color;
                    pointLight.Intensity = light.Intensity;
                    pointLight.Range = light.Range;
                    break;
                }

                case EModelLightKind.Spot:
                {
                    var spotLight =
                        sceneObject.AddComponent<SpotLight>();
                    spotLight.Color = light.Color;
                    spotLight.Intensity = light.Intensity;
                    spotLight.Range = light.Range;
                    spotLight.InnerConeAngle = light.InnerConeAngle;
                    spotLight.OuterConeAngle = light.OuterConeAngle;
                    break;
                }
            }
        }

        foreach (var childIndex in node.Children)
        {
            SpawnNode(
                sceneInstance,
                sceneObject,
                model,
                fallbackMaterial,
                childIndex,
                nodeObjects);
        }
    }

    private static MeshRenderer CreateMeshRenderer(
        SceneObject sceneObject,
        Model model,
        ModelNode node,
        int nodeIndex)
    {
        if (node.SkinIndex is not { } skinIndex)
            return sceneObject.AddComponent<MeshRenderer>();

        var renderer = sceneObject.AddComponent<SkinnedMeshRenderer>();
        renderer.ConfigureSkin(nodeIndex, skinIndex, model.Skins[skinIndex].Joints.Count);
        return renderer;
    }

    private static void ValidateSkinBinding(Model model, ModelNode node, int meshIndex)
    {
        if (node.SkinIndex is not { } skinIndex)
            return;
        var jointCount = model.Skins[skinIndex].Joints.Count;
        foreach (var primitive in model.Meshes[meshIndex].Primitives)
        {
            if (!primitive.IsSkinned)
                throw new InvalidDataException($"Skinned node '{node.Name}' uses a primitive without JOINTS_0/WEIGHTS_0.");
            foreach (var vertex in primitive.Vertices)
            {
                if (vertex.Joints.X >= jointCount || vertex.Joints.Y >= jointCount ||
                    vertex.Joints.Z >= jointCount || vertex.Joints.W >= jointCount)
                {
                    throw new InvalidDataException($"Skinned node '{node.Name}' contains a joint index outside skin {skinIndex}.");
                }
            }
        }
    }

    private Material ResolveMaterial(
        Model model,
        int meshIndex,
        int primitiveIndex,
        Material? fallbackMaterial)
    {
        if (_litShader is null)
            return CloneFallback(fallbackMaterial) ?? CreateDefaultMaterial(model);

        if (meshIndex < 0 || meshIndex >= model.Meshes.Count)
            return CloneFallback(fallbackMaterial) ?? CreateDefaultMaterial(model);

        var primitives = model.Meshes[meshIndex].Primitives;
        if (primitiveIndex < 0 || primitiveIndex >= primitives.Count)
            return CloneFallback(fallbackMaterial) ?? CreateDefaultMaterial(model);

        var materialIndex = primitives[primitiveIndex].MaterialIndex;
        if (materialIndex is null ||
            materialIndex < 0 ||
            materialIndex >= model.Materials.Count)
        {
            return CloneFallback(fallbackMaterial) ?? CreateDefaultMaterial(model);
        }

        var source = model.Materials[materialIndex.Value];
        var parameters =
            new Dictionary<string, Vecxy.Assets.MaterialParameter>(
            StringComparer.Ordinal)
        {
            ["uColor"] = new VectorMaterialParameter(source.BaseColor),
            ["uTint"] = new VectorMaterialParameter(Vector4.One),
            ["uHasNormalTexture"] = new FloatMaterialParameter(
                source.NormalTexture is null ? 0.0f : 1.0f),
            ["uHasMetallicRoughnessTexture"] = new FloatMaterialParameter(
                source.MetallicRoughnessTexture is null ? 0.0f : 1.0f),
            ["uMetallicFactor"] = new FloatMaterialParameter(source.MetallicFactor),
            ["uRoughnessFactor"] = new FloatMaterialParameter(
                Math.Clamp(source.RoughnessFactor, 0.04f, 1.0f)),
            ["uEmissiveColor"] = new VectorMaterialParameter(
                new Vector4(source.EmissiveColor, 1.0f))
        };

        if (source.BaseColorTexture is not null)
        {
            parameters["uTexture"] =
                new EmbeddedTextureMaterialParameter(
                    source.BaseColorTexture, Vector2.One, Vector2.Zero, source.BaseColorSampler);
        }

        if (source.NormalTexture is not null)
        {
            parameters["uNormalTexture"] =
                new EmbeddedTextureMaterialParameter(source.NormalTexture, Vector2.One, Vector2.Zero, source.NormalSampler);
        }

        if (source.MetallicRoughnessTexture is not null)
        {
            parameters["uMetallicRoughnessTexture"] =
                new EmbeddedTextureMaterialParameter(source.MetallicRoughnessTexture, Vector2.One, Vector2.Zero, source.MetallicRoughnessSampler);
        }

        return new Material(
            _litShader,
            parameters,
            $"{model.Source.Metadata.Path}::{source.Name}",
            source.BaseColor.W < 0.999f
                ? EMaterialSurface.Transparent
                : EMaterialSurface.Opaque);
    }

    private Material CreateDefaultMaterial(Model model)
    {
        if (_litShader is null)
            throw new InvalidOperationException(
                "Default material cannot be created because Lit shader is unavailable.");

        var parameters =
            new Dictionary<string, Vecxy.Assets.MaterialParameter>(
                StringComparer.Ordinal)
            {
                ["uColor"] = new VectorMaterialParameter(Vector4.One),
                ["uTint"] = new VectorMaterialParameter(Vector4.One)
            };

        return new Material(
            _litShader,
            parameters,
            $"{model.Source.Metadata.Path}::Default");
    }

    private static Material? CloneFallback(Material? material)
    {
        return material?.Clone();
    }

    private bool RenderSubmittedViews(
        ISet<IRenderTarget> presentedTargets,
        out Vector4 gameOutputClearColor)
    {
        device.GL.Disable(EnableCap.DepthTest);
        var renderedGameOutputView = false;
        gameOutputClearColor = Vector4.Zero;

        foreach (var view in _views.Where(view => view.Enabled))
        {
            if (view.UsesGameOutputTarget)
            {
                renderedGameOutputView = true;
                gameOutputClearColor = view.ClearColor;
            }

            view.Target.Bind(device);
            device.GL.ClearColor(
                view.ClearColor.X,
                view.ClearColor.Y,
                view.ClearColor.Z,
                view.ClearColor.W);
            device.GL.Clear(
                ClearBufferMask.ColorBufferBit);

            var aspectCorrection =
                (float)view.Target.Height /
                Math.Max(1, view.Target.Width);
            var viewTransform =
                Matrix4x4.CreateScale(
                    aspectCorrection,
                    1.0f,
                    1.0f);

            foreach (var item in view.Items
                         .Where(item => item.Enabled)
                         .OrderBy(item => item.Phase))
            {
                ApplyMaterialState(item.Material);
                var shader =
                    materials.Bind(item.Material);
                shader.Set(
                    "uTransform",
                    item.Transform * viewTransform);
                item.Mesh.Draw();
                statistics.RecordDraw();
            }

            device.GL.Disable(EnableCap.Blend);
            device.GL.DepthMask(true);

            presentedTargets.Add(view.Target);
        }

        return renderedGameOutputView;
    }

    private void PresentGameOutputView(
        Vector4 clearColor,
        bool renderToSceneViewport)
    {
        if (_sceneTarget is null)
            return;

        _presentedSceneTarget = _sceneTarget;
        if (renderToSceneViewport)
            return;

        DrawCopyPass(
            _sceneTarget,
            backbuffer,
            clearColor);
    }

    private void DrawCopyPass(
        SceneRenderTarget input,
        IRenderTarget output,
        Vector4 clearColor)
    {
        if (_fullscreenQuad is null)
            return;

        output.Bind(device);
        device.GL.Disable(EnableCap.DepthTest);
        device.GL.DepthMask(false);
        device.GL.ClearColor(
            clearColor.X,
            clearColor.Y,
            clearColor.Z,
            clearColor.W);
        device.GL.Clear(ClearBufferMask.ColorBufferBit);

        var shader = ResolveCopyPostProcessShader();
        shader.Bind();
        input.BindColorTexture(0);
        shader.Set("uSceneTexture", 0);
        shader.Set(
            "uTransform",
            Matrix4x4.CreateScale(2.0f, 2.0f, 1.0f));
        _fullscreenQuad.Draw();
        statistics.RecordDraw();
        device.GL.DepthMask(true);
    }

    private bool RenderActiveScene()
    {
        var scene = scenes.ActiveScene;
        var camera = FindActiveCamera();

        if (scene is null || camera is null)
            return false;

        var renderWidth =
            _sceneViewportWidth > 0
                ? _sceneViewportWidth
                : backbuffer.Width;
        var renderHeight =
            _sceneViewportHeight > 0
                ? _sceneViewportHeight
                : backbuffer.Height;

        RenderSceneCamera(scene, camera, renderWidth, renderHeight);
        PresentScene(scene, camera, renderWidth, renderHeight,
            _sceneViewportWidth > 0 && _sceneViewportHeight > 0);

        return true;
    }

    private void RenderOffscreenCameras(ISet<IRenderTarget> presentedTargets)
    {
        foreach (var removed in _cameraBuffers.Keys.Where(camera => camera.IsDestroyed).ToArray())
        {
            DisposeCameraBuffers(_cameraBuffers[removed]);
            _cameraBuffers.Remove(removed);
        }
        var scene = scenes.ActiveScene;
        if (scene is null)
            return;

        var cameras = FindActiveCameras();
        _activeCameras.Sort(static (left, right) => left.Priority.CompareTo(right.Priority));
        foreach (var camera in cameras)
        {
            if (camera.TargetTexture is null)
                continue;
            var target = camera.TargetTexture!;
            RenderCameraToTarget(scene, camera, target);
            presentedTargets.Add(target);
        }
    }

    private void RenderCameraToTarget(SceneInstance scene, Camera camera, SceneRenderTarget target)
    {
        var presented = _presentedSceneTarget;
        var previous = CaptureCameraBuffers();
        RestoreCameraBuffers(_cameraBuffers.GetValueOrDefault(camera));
        try
        {
            RenderSceneCamera(scene, camera, target.Width, target.Height);
            PresentScene(scene, camera, target.Width, target.Height, false, target);
            _sceneTarget!.CopyDepthTo(target);
        }
        finally
        {
            _cameraBuffers[camera] = CaptureCameraBuffers();
            RestoreCameraBuffers(previous);
            _presentedSceneTarget = presented;
        }
    }

    private void RenderSceneCamera(SceneInstance scene, Camera camera, int renderWidth, int renderHeight)
    {
        _sceneTarget ??= new SceneRenderTarget(device, sampleDepth: true, hdr: true);
        _postProcessTargetA ??= new SceneRenderTarget(device, hdr: true);
        _postProcessTargetB ??= new SceneRenderTarget(device, hdr: true);
        _sceneTarget.EnsureSize(renderWidth, renderHeight);
        _sceneTarget.Bind(device);
        device.GL.Enable(EnableCap.DepthTest);
        device.GL.DepthMask(true);
        device.GL.ClearColor(
            camera.ClearColor.X,
            camera.ClearColor.Y,
            camera.ClearColor.Z,
            camera.ClearColor.W);
        device.GL.Clear(
            ClearBufferMask.ColorBufferBit |
            ClearBufferMask.DepthBufferBit);

        _linearRendering = camera.RenderQuality.Hdr;
        DrawSkybox(camera, scene.Lighting.Skybox);

        var aspectRatio =
            Math.Max(1, renderWidth) /
            (float)Math.Max(1, renderHeight);
        var viewProjection =
            camera.ViewMatrix *
            camera.GetProjectionMatrix(aspectRatio);
        var lighting = CollectLighting(scene, camera.Transform.WorldPosition);

        PrepareLightingBuffers(scene, camera, viewProjection, lighting, _sceneTarget);
        DrawSprites(scene, viewProjection);

        _profiler?.Begin("World", statistics.DrawCalls);
        DrawMeshRenderers(scene, camera, viewProjection, lighting, _sceneTarget);
        DrawWorld(new RenderWorldContext(scene, camera, viewProjection, renderWidth, renderHeight));
        DrawWorldSurfaces(scene, camera, viewProjection, lighting, _sceneTarget);
        _profiler?.End(statistics.DrawCalls);
        DrawViewModels(camera, viewProjection, lighting, _sceneTarget);
        MaskViewModels(camera, viewProjection, lighting, _sceneTarget);
    }

    private void DrawSkybox(
        Camera camera,
        SceneSkyboxSettings settings)
    {
        if (!settings.Enabled ||
            !settings.HasAllFaces ||
            !EnsureSkyboxInitialized() ||
            _skyboxShader.HasError)
        {
            return;
        }

        var cubemap = _skybox?.Resolve(
            assets,
            device,
            settings);

        if (cubemap is null)
            return;

        var shader = shaders.Get(_skyboxShader);
        var view = camera.ViewMatrix;
        view.M41 = 0.0f;
        view.M42 = 0.0f;
        view.M43 = 0.0f;

        var aspectRatio =
            Math.Max(1, _sceneTarget?.Width ?? backbuffer.Width) /
            (float)Math.Max(1, _sceneTarget?.Height ?? backbuffer.Height);
        var viewProjection =
            view *
            camera.GetProjectionMatrix(aspectRatio);

        device.GL.DepthMask(false);
        device.GL.DepthFunc(DepthFunction.Lequal);

        shader.Bind();
        cubemap.Bind(0);
        shader.Set("uSkybox", 0);
        shader.Set("uLinearOutput", _linearRendering ? 1 : 0);
        shader.Set("uSkyboxRotation", CreateSkyboxRotation(settings.Rotation));
        shader.Set("uViewProjection", viewProjection);
        shader.Set("uSkyboxTint", settings.Tint);
        shader.Set("uSkyboxExposure", settings.Exposure);
        _skyboxCube.Draw();
        statistics.RecordDraw();

        device.GL.DepthFunc(DepthFunction.Less);
        device.GL.DepthMask(true);
    }

    [MemberNotNullWhen(true, nameof(_skyboxShader), nameof(_skyboxCube), nameof(_skybox))]
    private bool EnsureSkyboxInitialized()
    {
        if (_skyboxShader is not null && _skyboxCube is not null && _skybox is not null)
            return true;
        if (_skyboxUnavailable || !assets.Exists("Shaders/Skybox.glsl"))
        {
            _skyboxUnavailable = true;
            return false;
        }

        _skyboxShader = assets.Load<ShaderAsset>("Shaders/Skybox.glsl");
        _skyboxCube = CreateSkyboxCube();
        _skybox = new SkyboxRuntime();
        return true;
    }

    private static Matrix4x4 CreateSkyboxRotation(Vector3 rotationDegrees)
    {
        const float degToRad = MathF.PI / 180.0f;
        return Matrix4x4.CreateFromYawPitchRoll(
            rotationDegrees.Y * degToRad,
            rotationDegrees.X * degToRad,
            rotationDegrees.Z * degToRad);
    }

    private void PresentScene(
        SceneInstance scene,
        Camera camera,
        int renderWidth,
        int renderHeight,
        bool renderToSceneViewport,
        SceneRenderTarget? destination = null)
    {
        if (_sceneTarget is null || _postProcessTargetA is null ||
            _postProcessTargetB is null || _fullscreenQuad is null)
            return;

        var effects = GetActivePostProcessEffects(camera);
        _presentedSceneTarget = null;
        SceneRenderTarget result = _sceneTarget;
        _postProcessTargetA.EnsureSize(renderWidth, renderHeight);
        _postProcessTargetB.EnsureSize(renderWidth, renderHeight);
        _profiler?.Begin("Post", statistics.DrawCalls);
        ResolveHdr(camera, result, _postProcessTargetA);
        result = _postProcessTargetA;
        if (effects.Length > 0)
        {
            foreach (var effect in effects)
            {
                var output = ReferenceEquals(result, _postProcessTargetA)
                    ? _postProcessTargetB : _postProcessTargetA;
                DrawPostProcessPass(shaders.Get(effect.GetShaderAsset(assets)), result, output,
                    camera, effect, new Vector2(renderWidth, renderHeight));
                result = output;
            }
        }

        _profiler?.End(statistics.DrawCalls);
        if (_afterPostWorldCallbacks.Count > 0)
        {
            // Post effects only write color. Use the original scene depth so a
            // sharp world canvas still stays behind walls and other geometry.
            if (!ReferenceEquals(result, _sceneTarget)) _sceneTarget.CopyDepthTo(result);
            result.Bind(device);
            var aspect = Math.Max(1, renderWidth) / (float)Math.Max(1, renderHeight);
            var viewProjection = camera.ViewMatrix * camera.GetProjectionMatrix(aspect);
            DrawWorld(new RenderWorldContext(scene, camera, viewProjection,
                renderWidth, renderHeight, AfterPostProcessing: true));
        }

        if (renderToSceneViewport)
            _presentedSceneTarget = result;
        else
            DrawPostProcessPass(ResolveCopyPostProcessShader(), result, destination ?? (IRenderTarget)backbuffer,
                camera, null, new Vector2(renderWidth, renderHeight));
    }

    private Shader ResolveCopyPostProcessShader()
    {
        return _copyPostShader is { HasError: false }
            ? shaders.Get(_copyPostShader)
            : shaders.GetFallback();
    }

    private void DrawPostProcessPass(
        Shader shader,
        SceneRenderTarget input,
        IRenderTarget output,
        Camera camera,
        APostProcessEffect? effect,
        Vector2 resolution)
    {
        output.Bind(device);
        device.GL.Disable(EnableCap.DepthTest);
        device.GL.DepthMask(false);
        device.GL.ClearColor(
            camera.ClearColor.X,
            camera.ClearColor.Y,
            camera.ClearColor.Z,
            camera.ClearColor.W);
        device.GL.Clear(ClearBufferMask.ColorBufferBit);

        shader.Bind();
        input.BindColorTexture(0);
        shader.Set("uSceneTexture", 0);
        if (effect?.RequiresSceneDepth == true)
        {
            _sceneTarget!.BindDepthTexture(1);
            shader.Set("uSceneDepth", 1);
        }

        var context = new PostProcessContext(
            resolution,
            _time,
            camera, input.ColorTexture.Handle);

        shader.Set("uResolution", context.Resolution);
        shader.Set("uTime", context.Time);

        effect?.Apply(shader, context);

        shader.Set(
            "uTransform",
            Matrix4x4.CreateScale(2.0f, 2.0f, 1.0f));
        _fullscreenQuad!.Draw();
        statistics.RecordDraw();
        device.GL.DepthMask(true);
        if (effect?.PreserveWorldSurfaces == true) PreserveWorldSurfaces(input, output);
    }

    private APostProcessEffect[] GetActivePostProcessEffects(
        Camera camera)
    {
        if (!camera.UsePostProcessing)
            return [];

        var postProcessing = camera.SceneObject?.GetComponent<PostProcessing>() is { IsActive: true } own
            ? own : FindActivePostProcessing();
        if (postProcessing is null)
            return [];

        return postProcessing.EnumerateEffects()
            .Where(effect => effect.Enabled)
            .OrderBy(effect => effect.Order)
            .ToArray();
    }

    private void Draw(
        MeshRenderer renderer,
        Camera camera,
        Matrix4x4 viewProjection,
        SceneLighting lighting)
    {
        try
        {
            var modelTransform =
                renderer.Transform.WorldMatrix;
            ApplyMaterialState(renderer.Material);
            var face = renderer.Mesh.HasFaceCoordinates ? FindFaceSprites(renderer.SceneObject) : null;
            var shader = materials.Bind(renderer.Material, face?.ResolveAtlas(device), face?.Sampler ?? default);

            ApplyLighting(shader, camera, lighting);
            if (renderer.Material.Surface == EMaterialSurface.Transparent)
            {
                shader.Set("uSsaoEnabled", 0);
                shader.Set("uDepthCullEnabled", 0);
            }
            DrawMeshGeometry(renderer, shader, modelTransform, viewProjection);
        }
        catch (Exception exception)
        {
            Logger.Error(
                exception,
                $"Could not render '{renderer.SceneObject?.Name ?? "destroyed object"}'.");
        }
    }

    private static FaceSprites? FindFaceSprites(SceneObject? owner)
    {
        for (; owner is not null; owner = owner.Parent)
            if (owner.GetComponent<FaceSprites>() is { IsActive: true } face)
                return face;
        return null;
    }

    private void DrawMeshGeometry(MeshRenderer renderer, Shader shader, Matrix4x4 model, Matrix4x4 viewProjection)
    {
        if (renderer is SkinnedMeshRenderer skinned)
        {
            shader.Set("uSkinningEnabled", 1);
            shader.Set("uBones[0]", skinned.BoneMatrixSpan);
        }
        else
        {
            shader.Set("uSkinningEnabled", 0);
        }
        var displacement = renderer.Displacement;
        var active = displacement.Radius > 0 && displacement.Offset != 0;
        shader.Set("uVerticalOffset", active ? displacement.Offset : 0f);
        if (active)
            shader.Set("uDisplacementSphere", new Vector4(displacement.Center, displacement.Radius));
        shader.Set("uModel", model);
        shader.Set("uTransform", model * viewProjection);
        renderer.Mesh.Draw();
        statistics.RecordDraw();
    }

    private void DrawSprites(
        SceneInstance scene,
        Matrix4x4 viewProjection)
    {
        if (_fullscreenQuad is null ||
            _spriteShader is null ||
            _spriteShader.HasError)
        {
            return;
        }

        CollectSpriteRenderers(scene);
        if (_spriteRenderers.Count == 0)
            return;
        _spriteRenderers.Sort(static (left, right) =>
        {
            var layer = left.SortingLayer.CompareTo(right.SortingLayer);
            if (layer != 0)
                return layer;
            var order = left.OrderInLayer.CompareTo(right.OrderInLayer);
            if (order != 0)
                return order;
            return (left.SceneObject?.Id ?? 0).CompareTo(right.SceneObject?.Id ?? 0);
        });

        var shader = shaders.Get(_spriteShader);
        device.GL.Disable(EnableCap.DepthTest);
        device.GL.DepthMask(false);
        device.GL.Enable(EnableCap.Blend);
        device.GL.BlendFunc(
            BlendingFactor.SrcAlpha,
            BlendingFactor.OneMinusSrcAlpha);

        foreach (var renderer in _spriteRenderers)
        {
            try
            {
                var size = renderer.LocalSize;
                var pivotOffset = new Vector3(
                    (0.5f - renderer.Pivot.X) * size.X,
                    (0.5f - renderer.Pivot.Y) * size.Y,
                    0.0f);
                var model =
                    Matrix4x4.CreateScale(size.X, size.Y, 1.0f) *
                    Matrix4x4.CreateTranslation(pivotOffset) *
                    renderer.Transform.WorldMatrix;

                shader.Bind();
                textures.Get(renderer.TextureReference).Bind(0, renderer.Sampler);
                shader.Set("uTexture", 0);
                shader.Set("uLinearOutput", _linearRendering ? 1 : 0);
                shader.Set("uColor", renderer.Color);
                shader.Set("uAlphaCutoff", renderer.AlphaCutoff);
                shader.Set("uFlipX", renderer.FlipX ? 1 : 0);
                shader.Set("uFlipY", renderer.FlipY ? 1 : 0);
                var texture = renderer.Texture;
                var source = renderer.SourceRect ?? new Rect(
                    0,
                    0,
                    texture.Width,
                    texture.Height);
                shader.Set("uUvRect", new Vector4(
                    source.X / texture.Width,
                    source.Y / texture.Height,
                    source.Right / texture.Width,
                    source.Bottom / texture.Height));
                shader.Set("uTransform", model * viewProjection);
                _fullscreenQuad.Draw();
                statistics.RecordDraw();
            }
            catch (Exception exception)
            {
                Logger.Error(
                    exception,
                    $"Could not render sprite '{renderer.SceneObject?.Name ?? "destroyed object"}'.");
            }
        }

        device.GL.Disable(EnableCap.Blend);
        device.GL.DepthMask(true);
        device.GL.Enable(EnableCap.DepthTest);
    }

    private void CollectMeshRenderers(SceneInstance scene, Camera camera)
    {
        _meshRenderers.Clear();
        _viewModelRenderers.Clear();
        foreach (var sceneObject in scene.Objects)
        {
            if (!sceneObject.IsActive)
                continue;
            if (sceneObject.GetComponent<MeshRenderer>() is
                {
                    IsActive: true,
                    IsConfigured: true
                } renderer)
            {
                var viewModel = FindViewModel(sceneObject);
                if (viewModel is null)
                    _meshRenderers.Add(renderer);
                else if (ReferenceEquals(viewModel.Camera, camera))
                    _viewModelRenderers.Add(renderer);
            }
        }
    }

    private static ViewModel? FindViewModel(SceneObject sceneObject)
    {
        for (SceneObject? owner = sceneObject; owner is not null; owner = owner.Parent)
            if (owner.GetComponent<ViewModel>() is { IsActive: true } viewModel)
                return viewModel;
        return null;
    }

    private void DrawMeshRenderers(
        SceneInstance scene,
        Camera camera,
        Matrix4x4 viewProjection,
        SceneLighting lighting,
        SceneRenderTarget target)
    {
        // PrepareLightingBuffers already collected this camera’s meshes.
        if (_meshRenderers.Count == 0)
            return;

        DrawOpaqueMeshes(_meshRenderers, camera, viewProjection, lighting);
        DrawDecals(scene, camera, viewProjection, lighting);
        if (!Wireframe && _fullscreenQuad is { } quad)
        {
            _outlineRenderer ??= new OutlineRenderer(assets, device, shaders, textures, statistics, DrawMeshGeometry);
            _outlineRenderer.Draw(scene, target, quad, viewProjection, _meshRenderers);
        }
    }

    private void DrawViewModels(Camera camera, Matrix4x4 viewProjection, SceneLighting lighting, SceneRenderTarget target)
    {
        if (_viewModelRenderers.Count == 0)
            return;

        // Keep the scene depth texture intact for post-processing.
        _drawingViewModel = true;
        target.BindViewModelDepth();
        var gl = device.GL;
        gl.Enable(EnableCap.DepthTest);
        gl.DepthFunc(DepthFunction.Less);
        gl.DepthMask(true);
        gl.Clear(ClearBufferMask.DepthBufferBit);
        try
        {
            DrawOpaqueMeshes(_viewModelRenderers, camera, viewProjection, lighting);
            DrawTransparentMeshes(_viewModelRenderers, camera, viewProjection, lighting);
        }
        finally
        {
            gl.DepthMask(true);
            gl.Disable(EnableCap.Blend);
            target.RestoreSceneDepth();
            _drawingViewModel = false;
        }
    }

    private static bool VisibleForCamera(MeshRenderer renderer, Matrix4x4 viewProjection)
    {
        // Custom vertex shaders may displace geometry outside the mesh bounds.
        return !renderer.UsesStandardGeometry || renderer.IntersectsFrustum(viewProjection);
    }

    private void DrawOpaqueMeshes(List<MeshRenderer> renderers, Camera camera, Matrix4x4 viewProjection, SceneLighting lighting)
    {
        renderers.Sort(static (left, right) =>
            GetEffectiveRenderPhase(left).CompareTo(GetEffectiveRenderPhase(right)));
        foreach (var renderer in renderers)
            if (GetEffectiveRenderPhase(renderer) != ERenderPhase.Transparent && VisibleForCamera(renderer, viewProjection))
                Draw(renderer, camera, viewProjection, lighting);
    }

    private void DrawTransparentMeshes(
        List<MeshRenderer> renderers, Camera camera, Matrix4x4 viewProjection, SceneLighting lighting)
    {
        var cameraPosition = camera.Transform.WorldPosition;
        renderers.Sort((left, right) =>
            Vector3.DistanceSquared(right.Transform.WorldPosition, cameraPosition)
                .CompareTo(Vector3.DistanceSquared(left.Transform.WorldPosition, cameraPosition)));
        foreach (var renderer in renderers)
        {
            if (GetEffectiveRenderPhase(renderer) != ERenderPhase.Transparent || !VisibleForCamera(renderer, viewProjection))
                continue;
            Draw(renderer, camera, viewProjection, lighting);
        }
    }

    private void DrawDecals(SceneInstance scene, Camera camera, Matrix4x4 viewProjection, SceneLighting lighting)
    {
        if (_litShader is not { HasError: false } || Wireframe)
            return;

        _decals.Clear();
        foreach (var obj in scene.Objects)
            if (obj.IsActive)
                obj.GetComponents(_decals);
        _decals.RemoveAll(static decal => !decal.IsActive || decal.Opacity <= 0 || decal.Texture is not { HasError: false });
        if (_decals.Count == 0)
            return;
        _decals.Sort(static (left, right) =>
        {
            var order = left.Order.CompareTo(right.Order);
            return order != 0 ? order : left.SceneObject!.Id.CompareTo(right.SceneObject!.Id);
        });

        var shader = shaders.Get(_litShader);
        if (ReferenceEquals(shader, shaders.GetFallback()))
            return;
        var gl = device.GL;
        shader.Bind();
        ApplyLighting(shader, camera, lighting);
        shader.Set("uDecalEnabled", 1);
        shader.Set("uDecalTexture", 0);
        gl.DepthFunc(DepthFunction.Equal);
        gl.DepthMask(false);
        gl.Enable(EnableCap.Blend);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        try
        {
            foreach (var decal in _decals)
            {
                var projector = Matrix4x4.CreateScale(decal.Size) * decal.Transform.WorldMatrix;
                if (!Matrix4x4.Invert(projector, out var inverse))
                    continue;
                var normal = Vector3.Normalize(new Vector3(inverse.M13, inverse.M23, inverse.M33));
                if (!float.IsFinite(normal.X))
                    continue;
                shader.Set("uWorldToDecal", inverse);
                shader.Set("uDecalNormal", normal);
                shader.Set("uDecalFacing", MathF.Cos(decal.MaxSurfaceAngle * (MathF.PI / 180)));
                shader.Set("uDecalOpacity", decal.Opacity);
                textures.Get(decal.Texture!).Bind(0, TextureSamplerState.LinearClamp);
                foreach (var renderer in _meshRenderers)
                {
                    if (!renderer.ReceiveDecals || GetEffectiveRenderPhase(renderer) != ERenderPhase.Opaque)
                        continue;
                    var model = renderer.Transform.WorldMatrix;
                    if (renderer is SkinnedMeshRenderer || OverlapsDecal(renderer.Mesh, model * inverse))
                        DrawMeshGeometry(renderer, shader, model, viewProjection);
                }
            }
        }
        finally
        {
            shader.Set("uDecalEnabled", 0);
            gl.DepthFunc(DepthFunction.Less);
            gl.DepthMask(true);
            gl.Disable(EnableCap.Blend);
        }
    }

    private static bool OverlapsDecal(Mesh mesh, Matrix4x4 meshToDecal)
    {
        var half = mesh.BoundsSize * 0.5f;
        var extent = Vector3.Abs(Vector3.TransformNormal(new Vector3(half.X, 0, 0), meshToDecal))
            + Vector3.Abs(Vector3.TransformNormal(new Vector3(0, half.Y, 0), meshToDecal))
            + Vector3.Abs(Vector3.TransformNormal(new Vector3(0, 0, half.Z), meshToDecal));
        var edge = Vector3.Abs(Vector3.Transform(mesh.BoundsCenter, meshToDecal)) - extent;
        return edge.X <= .5f && edge.Y <= .5f && edge.Z <= .5f;
    }

    private void CollectSpriteRenderers(SceneInstance scene)
    {
        _spriteRenderers.Clear();
        foreach (var sceneObject in scene.Objects)
        {
            if (!sceneObject.IsActive)
                continue;
            if (sceneObject.GetComponent<SpriteRenderer>() is
                {
                    IsActive: true,
                    IsConfigured: true
                } renderer)
            {
                _spriteRenderers.Add(renderer);
            }
        }
    }

    private void ApplyMaterialState(Material material)
    {
        if (_drawingWorldMask)
        {
            device.GL.Enable(EnableCap.Blend);
            device.GL.BlendFunc(BlendingFactor.Zero, material.Surface == EMaterialSurface.Transparent
                ? BlendingFactor.OneMinusSrcAlpha : BlendingFactor.Zero);
            device.GL.DepthMask(false);
            return;
        }
        switch (material.Surface)
        {
            case EMaterialSurface.Transparent:
                device.GL.Enable(EnableCap.Blend);
                device.GL.BlendFunc(
                    BlendingFactor.SrcAlpha,
                    BlendingFactor.OneMinusSrcAlpha);
                device.GL.DepthMask(false);
                break;

            case EMaterialSurface.Cutout:
            case EMaterialSurface.Opaque:
            default:
                device.GL.Disable(EnableCap.Blend);
                device.GL.DepthMask(true);
                break;
        }
    }

    private static ERenderPhase GetEffectiveRenderPhase(MeshRenderer renderer)
    {
        return renderer.Material.Surface == EMaterialSurface.Transparent
            ? ERenderPhase.Transparent
            : renderer.Phase;
    }

    private static SceneLighting CollectLighting(
        Vecxy.Scene.SceneInstance sceneInstance, Vector3 eye)
    {
        var pointLights = new List<PointLightData>(MaxPointLights);
        var spotLights = new List<SpotLightData>(MaxSpotLights);
        var directionalLights =
            new List<DirectionalLightData>(MaxDirectionalLights);
        var global = new GlobalLightingData(
            sceneInstance.Lighting.AmbientSkyColor,
            sceneInstance.Lighting.AmbientGroundColor,
            sceneInstance.Lighting.AmbientIntensity,
            sceneInstance.Lighting.DirectLightIntensityScale,
            sceneInstance.Lighting.SpecularStrength,
            sceneInstance.Lighting.Exposure);
        FogData? fog = sceneInstance.Lighting.Fog.Enabled
            ? CreateFogData(sceneInstance.Lighting.Fog)
            : null;

        foreach (var sceneObject in sceneInstance.Objects)
        {
            if (!sceneObject.IsActive)
                continue;

            if (sceneObject.GetComponent<PointLight>() is
                { IsActive: true } pointLight)
            {
                pointLights.Add(
                    new PointLightData(
                        pointLight.Transform.WorldPosition,
                        pointLight.Color,
                        pointLight.Intensity,
                        pointLight.Range));
            }

            if (spotLights.Count < MaxSpotLights &&
                sceneObject.GetComponent<SpotLight>() is
                { IsActive: true } spotLight)
            {
                spotLights.Add(
                    new SpotLightData(
                        spotLight.Transform.WorldPosition,
                        Vector3.Normalize(spotLight.Transform.Forward),
                        spotLight.Color,
                        spotLight.Intensity,
                        spotLight.Range,
                        MathF.Cos(spotLight.InnerConeAngle),
                        MathF.Cos(spotLight.OuterConeAngle)));
            }

            if (directionalLights.Count < MaxDirectionalLights &&
                sceneObject.GetComponent<DirectionalLight>() is
                { IsActive: true } directionalLight)
            {
                directionalLights.Add(
                    new DirectionalLightData(
                        Vector3.Normalize(
                            directionalLight.Transform.Forward),
                        directionalLight.Color,
                        directionalLight.Intensity));
            }
        }

        // Preserve the usual ordering unless the scene exceeds the shader budget.
        if (pointLights.Count > MaxPointLights)
        {
            pointLights = pointLights.OrderBy(light => Vector3.DistanceSquared(eye, light.Position))
                .Take(MaxPointLights).ToList();
        }
        return new SceneLighting(
            global,
            directionalLights.ToArray(),
            pointLights.ToArray(),
            spotLights.ToArray(),
            fog);
    }

    private static FogData CreateFogData(SceneFogSettings fog)
    {
        return new FogData(
            fog.Mode,
            fog.Color,
            fog.StartDistance,
            fog.EndDistance,
            fog.Density,
            fog.HeightEnabled,
            fog.Height,
            fog.HeightFalloff,
            fog.VolumetricStrength);
    }

    private void ApplyLighting(
        Shader shader,
        Camera camera,
        SceneLighting lighting)
    {
        ApplyLightingBuffers(shader, camera);
        if (ReferenceEquals(shader.LightingContext, _lightingContext)) return;
        var global = lighting.Global;
        var ambientSky = global.AmbientSkyColor * global.AmbientIntensity;
        var ambientGround = global.AmbientGroundColor * global.AmbientIntensity;

        shader.Set(
            "uCameraPosition",
            camera.Transform.WorldPosition);
        shader.Set("uAmbientSkyColor", ambientSky);
        shader.Set("uAmbientGroundColor", ambientGround);
        shader.Set("uExposure", global.Exposure);
        shader.Set("uSpecularStrength", global.SpecularStrength);

        if (lighting.Fog is { } fog)
        {
            shader.Set("uFogEnabled", 1);
            shader.Set("uFogMode", fog.Mode == EFogMode.Linear ? 0 : 1);
            shader.Set("uFogColor", fog.Color);
            shader.Set("uFogStart", fog.StartDistance);
            shader.Set("uFogEnd", fog.EndDistance);
            shader.Set("uFogDensity", fog.Density);
            shader.Set("uHeightFogEnabled", fog.HeightFogEnabled ? 1 : 0);
            shader.Set("uFogHeight", fog.Height);
            shader.Set("uFogHeightFalloff", fog.HeightFalloff);
            shader.Set("uFogVolumetricStrength", fog.VolumetricStrength);
        }
        else
        {
            shader.Set("uFogEnabled", 0);
            shader.Set("uFogMode", 0);
            shader.Set("uFogColor", Vector3.Zero);
            shader.Set("uFogStart", 0.0f);
            shader.Set("uFogEnd", 1.0f);
            shader.Set("uFogDensity", 0.0f);
            shader.Set("uHeightFogEnabled", 0);
            shader.Set("uFogHeight", 0.0f);
            shader.Set("uFogHeightFalloff", 0.0f);
            shader.Set("uFogVolumetricStrength", 0.0f);
        }

        shader.Set(
            "uDirectionalLightCount",
            lighting.DirectionalLights.Length);
        for (var index = 0; index < lighting.DirectionalLights.Length; index++)
        {
            var light = lighting.DirectionalLights[index];
            shader.Set(
                $"uDirectionalLights[{index}].direction",
                light.Direction);
            shader.Set(
                $"uDirectionalLights[{index}].color",
                light.Color);
            shader.Set(
                $"uDirectionalLights[{index}].intensity",
                light.Intensity * global.DirectLightIntensityScale);
        }

        shader.Set(
            "uPointLightCount",
            lighting.PointLights.Length);
        for (var index = 0; index < lighting.PointLights.Length; index++)
        {
            var light = lighting.PointLights[index];
            shader.Set(
                $"uPointLights[{index}].position",
                light.Position);
            shader.Set(
                $"uPointLights[{index}].color",
                light.Color);
            shader.Set(
                $"uPointLights[{index}].intensity",
                light.Intensity * global.DirectLightIntensityScale);
            shader.Set(
                $"uPointLights[{index}].range",
                light.Range);
        }

        shader.Set(
            "uSpotLightCount",
            lighting.SpotLights.Length);
        for (var index = 0; index < lighting.SpotLights.Length; index++)
        {
            var light = lighting.SpotLights[index];
            shader.Set(
                $"uSpotLights[{index}].position",
                light.Position);
            shader.Set(
                $"uSpotLights[{index}].direction",
                light.Direction);
            shader.Set(
                $"uSpotLights[{index}].color",
                light.Color);
            shader.Set(
                $"uSpotLights[{index}].intensity",
                light.Intensity * global.DirectLightIntensityScale);
            shader.Set(
                $"uSpotLights[{index}].range",
                light.Range);
            shader.Set(
                $"uSpotLights[{index}].innerConeCos",
                light.InnerConeCos);
            shader.Set(
                $"uSpotLights[{index}].outerConeCos",
                light.OuterConeCos);
        }
        shader.LightingContext = _lightingContext;
    }

    private Camera? FindActiveCamera()
    {
        var scene = scenes.ActiveScene;
        if (scene is null)
            return null;

        Camera? best = null;
        foreach (var sceneObject in scene.Objects)
        {
            if (!sceneObject.IsActive)
                continue;
            var camera = sceneObject.GetComponent<Camera>();
            if (camera is not { IsActive: true, TargetTexture: null })
                continue;
            if (best is null || camera.Priority > best.Priority)
                best = camera;
        }
        return best;
    }

    private int CountActiveCameras()
    {
        var scene = scenes.ActiveScene;
        if (scene is null)
            return 0;

        var count = 0;
        foreach (var sceneObject in scene.Objects)
        {
            if (!sceneObject.IsActive)
                continue;
            if (sceneObject.GetComponent<Camera>() is { IsActive: true })
                count++;
        }
        return count;
    }

    private IReadOnlyList<Camera> FindActiveCameras()
    {
        _activeCameras.Clear();
        var scene = scenes.ActiveScene;
        if (scene is null)
            return _activeCameras;

        foreach (var sceneObject in scene.Objects)
        {
            if (!sceneObject.IsActive)
                continue;
            if (sceneObject.GetComponent<Camera>() is { IsActive: true } camera)
                _activeCameras.Add(camera);
        }
        return _activeCameras;
    }

    private PostProcessing? FindActivePostProcessing()
    {
        var scene = scenes.ActiveScene;
        if (scene is null)
            return null;

        return scene.Objects
            .Where(sceneObject => sceneObject.IsActive)
            .Select(sceneObject => sceneObject.GetComponent<PostProcessing>())
            .FirstOrDefault(component => component is { IsActive: true });
    }

    public void OnShutdown()
    {
        foreach (var view in _views)
            view.Clear();

        _views.Clear();
        _gameOverlayCallbacks.Clear();
        _worldCallbacks.Clear();
        _afterPostWorldCallbacks.Clear();
        _worldSurfaceCollectors.Clear();
        _overlayCallbacks.Clear();
        assets.UnregisterImporter<Model>();
        assets.UnregisterImporter<Material>();
        _profiler?.Dispose();
        DisposeLightingBuffers();
        _worldPostMask?.Dispose(); _worldPostMask = null;
        _worldPreserveSource?.Dispose(); _worldPreserveSource = null;
        _litShader?.Dispose();
        _litShader = null;
        _spriteShader?.Dispose();
        _spriteShader = null;
        _skyboxShader?.Dispose();
        _skyboxShader = null;
        _copyPostShader?.Dispose();
        _copyPostShader = null;
        _outlineRenderer?.Dispose();
        _outlineRenderer = null;
        _sceneTarget?.Dispose();
        _sceneTarget = null;
        _postProcessTargetA?.Dispose();
        _postProcessTargetA = null;
        _postProcessTargetB?.Dispose();
        _postProcessTargetB = null;
        _fullscreenQuad?.Dispose();
        _fullscreenQuad = null;
        _skyboxCube?.Dispose();
        _skyboxCube = null;
        _skybox?.Dispose();
        _skybox = null;
        meshes.Dispose();
        materials.Clear();
    }

    public void Dispose()
    {
    }

    private readonly record struct SceneLighting(
        GlobalLightingData Global,
        DirectionalLightData[] DirectionalLights,
        PointLightData[] PointLights,
        SpotLightData[] SpotLights,
        FogData? Fog);

    private readonly record struct GlobalLightingData(
        Vector3 AmbientSkyColor,
        Vector3 AmbientGroundColor,
        float AmbientIntensity,
        float DirectLightIntensityScale,
        float SpecularStrength,
        float Exposure);

    private readonly record struct DirectionalLightData(
        Vector3 Direction,
        Vector3 Color,
        float Intensity);

    private readonly record struct PointLightData(
        Vector3 Position,
        Vector3 Color,
        float Intensity,
        float Range);

    private readonly record struct SpotLightData(
        Vector3 Position,
        Vector3 Direction,
        Vector3 Color,
        float Intensity,
        float Range,
        float InnerConeCos,
        float OuterConeCos);

    private readonly record struct FogData(
        EFogMode Mode,
        Vector3 Color,
        float StartDistance,
        float EndDistance,
        float Density,
        bool HeightFogEnabled,
        float Height,
        float HeightFalloff,
        float VolumetricStrength);

    private sealed class SkyboxRuntime : IDisposable
    {
        private string? _positiveX;
        private string? _negativeX;
        private string? _positiveY;
        private string? _negativeY;
        private string? _positiveZ;
        private string? _negativeZ;
        private AssetRef<TextureAsset>? _px;
        private AssetRef<TextureAsset>? _nx;
        private AssetRef<TextureAsset>? _py;
        private AssetRef<TextureAsset>? _ny;
        private AssetRef<TextureAsset>? _pz;
        private AssetRef<TextureAsset>? _nz;
        private CubemapTexture? _cubemap;
        private int _pxVersion;
        private int _nxVersion;
        private int _pyVersion;
        private int _nyVersion;
        private int _pzVersion;
        private int _nzVersion;

        public CubemapTexture? Resolve(
            IAssetsManager assets,
            GraphicsDevice device,
            SceneSkyboxSettings settings)
        {
            ArgumentNullException.ThrowIfNull(assets);
            ArgumentNullException.ThrowIfNull(device);
            ArgumentNullException.ThrowIfNull(settings);

            if (!Matches(settings))
                ReloadFromPaths(assets, device, settings);
            else if (NeedsReload())
                ReloadFromExisting(device);

            return _cubemap;
        }

        public void Dispose()
        {
            _cubemap?.Dispose();
            _cubemap = null;
            DisposeRefs();
        }

        private bool Matches(SceneSkyboxSettings settings)
        {
            return string.Equals(_positiveX, settings.PositiveX, StringComparison.Ordinal) &&
                   string.Equals(_negativeX, settings.NegativeX, StringComparison.Ordinal) &&
                   string.Equals(_positiveY, settings.PositiveY, StringComparison.Ordinal) &&
                   string.Equals(_negativeY, settings.NegativeY, StringComparison.Ordinal) &&
                   string.Equals(_positiveZ, settings.PositiveZ, StringComparison.Ordinal) &&
                   string.Equals(_negativeZ, settings.NegativeZ, StringComparison.Ordinal);
        }

        private bool NeedsReload()
        {
            return _px is not null &&
                   _nx is not null &&
                   _py is not null &&
                   _ny is not null &&
                   _pz is not null &&
                   _nz is not null &&
                   (_pxVersion != _px.Version ||
                    _nxVersion != _nx.Version ||
                    _pyVersion != _py.Version ||
                    _nyVersion != _ny.Version ||
                    _pzVersion != _pz.Version ||
                    _nzVersion != _nz.Version);
        }

        private void ReloadFromPaths(
            IAssetsManager assets,
            GraphicsDevice device,
            SceneSkyboxSettings settings)
        {
            using var px = assets.Load<TextureAsset>(settings.PositiveX);
            using var nx = assets.Load<TextureAsset>(settings.NegativeX);
            using var py = assets.Load<TextureAsset>(settings.PositiveY);
            using var ny = assets.Load<TextureAsset>(settings.NegativeY);
            using var pz = assets.Load<TextureAsset>(settings.PositiveZ);
            using var nz = assets.Load<TextureAsset>(settings.NegativeZ);

            try
            {
                var cubemap = CreateCubemap(device, px, nx, py, ny, pz, nz);
                var oldCubemap = _cubemap;
                _cubemap = cubemap;
                oldCubemap?.Dispose();

                DisposeRefs();
                _px = px.Acquire();
                _nx = nx.Acquire();
                _py = py.Acquire();
                _ny = ny.Acquire();
                _pz = pz.Acquire();
                _nz = nz.Acquire();
                CaptureVersions();

                _positiveX = settings.PositiveX;
                _negativeX = settings.NegativeX;
                _positiveY = settings.PositiveY;
                _negativeY = settings.NegativeY;
                _positiveZ = settings.PositiveZ;
                _negativeZ = settings.NegativeZ;
            }
            catch (Exception exception)
            {
                DisposeRefs();
                _px = px.Acquire();
                _nx = nx.Acquire();
                _py = py.Acquire();
                _ny = ny.Acquire();
                _pz = pz.Acquire();
                _nz = nz.Acquire();
                CaptureVersions();

                _positiveX = settings.PositiveX;
                _negativeX = settings.NegativeX;
                _positiveY = settings.PositiveY;
                _negativeY = settings.NegativeY;
                _positiveZ = settings.PositiveZ;
                _negativeZ = settings.NegativeZ;
                Logger.Error(exception, "Skybox reload failed, keeping previous cubemap.");
            }
        }

        private void ReloadFromExisting(GraphicsDevice device)
        {
            if (_px is null ||
                _nx is null ||
                _py is null ||
                _ny is null ||
                _pz is null ||
                _nz is null)
            {
                return;
            }

            try
            {
                var cubemap = CreateCubemap(device, _px, _nx, _py, _ny, _pz, _nz);
                var oldCubemap = _cubemap;
                _cubemap = cubemap;
                oldCubemap?.Dispose();
            }
            catch (Exception exception)
            {
                Logger.Error(exception, "Skybox texture update failed, keeping previous cubemap.");
            }
            finally
            {
                CaptureVersions();
            }
        }

        private CubemapTexture CreateCubemap(
            GraphicsDevice device,
            AssetRef<TextureAsset> px,
            AssetRef<TextureAsset> nx,
            AssetRef<TextureAsset> py,
            AssetRef<TextureAsset> ny,
            AssetRef<TextureAsset> pz,
            AssetRef<TextureAsset> nz)
        {
            ThrowIfInvalid(px);
            ThrowIfInvalid(nx);
            ThrowIfInvalid(py);
            ThrowIfInvalid(ny);
            ThrowIfInvalid(pz);
            ThrowIfInvalid(nz);

            return new CubemapTexture(
                device,
                px.Value,
                nx.Value,
                py.Value,
                ny.Value,
                pz.Value,
                nz.Value);
        }

        private void CaptureVersions()
        {
            _pxVersion = _px?.Version ?? 0;
            _nxVersion = _nx?.Version ?? 0;
            _pyVersion = _py?.Version ?? 0;
            _nyVersion = _ny?.Version ?? 0;
            _pzVersion = _pz?.Version ?? 0;
            _nzVersion = _nz?.Version ?? 0;
        }

        private void DisposeRefs()
        {
            _px?.Dispose();
            _nx?.Dispose();
            _py?.Dispose();
            _ny?.Dispose();
            _pz?.Dispose();
            _nz?.Dispose();
            _px = null;
            _nx = null;
            _py = null;
            _ny = null;
            _pz = null;
            _nz = null;
            _pxVersion = 0;
            _nxVersion = 0;
            _pyVersion = 0;
            _nyVersion = 0;
            _pzVersion = 0;
            _nzVersion = 0;
        }

        private static void ThrowIfInvalid(AssetRef<TextureAsset> asset)
        {
            if (!asset.HasError)
                return;

            throw asset.Error ?? asset.LastError ?? new InvalidOperationException(
                $"Skybox texture '{asset.Metadata.Path}' is invalid.");
        }
    }
}
