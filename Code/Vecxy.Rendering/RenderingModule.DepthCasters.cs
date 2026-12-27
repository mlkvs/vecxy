using System.Numerics;
using Vecxy.Assets;
using Vecxy.Scene;

namespace Vecxy.Rendering;

public sealed partial class RenderingModule
{
    private readonly Dictionary<MeshRenderer, DepthCaster> _depthCasterStates = [];
    private readonly List<DepthCaster> _depthCasters = [], _staticDepthCasters = [], _animatedDepthCasters = [];
    private readonly List<ulong> _staticSceneCasters = [];
    private ulong _staticSceneRevision;
    private SceneInstance? _depthCasterScene;
    private ulong _depthRevision;
    private readonly record struct DepthAlpha(Texture Texture, TextureSamplerState Sampler,
        Vector2 Tiling, Vector2 Offset, float Alpha, float Cutoff);

    private sealed class DepthCaster(MeshRenderer renderer)
    {
        public readonly MeshRenderer Renderer = renderer;
        public Matrix4x4 Model;
        public Mesh? Mesh;
        public DepthAlpha Alpha;
        public Matrix4x4[] Bones = [];
        public ulong Revision;
        public RadialDisplacement Displacement;
        public bool Animated => Renderer is SkinnedMeshRenderer || Displacement.Offset != 0;
    }

    private void PrepareDepthCasters(SceneInstance scene)
    {
        if (!ReferenceEquals(_depthCasterScene, scene))
        {
            _depthCasterStates.Clear();
            _depthCasterScene = scene;
        }
        _depthCasters.Clear();
        _staticDepthCasters.Clear();
        _animatedDepthCasters.Clear();
        foreach (var renderer in _meshRenderers)
        {
            if (GetEffectiveRenderPhase(renderer) == ERenderPhase.Transparent) continue;
            if (!_depthCasterStates.TryGetValue(renderer, out var caster))
                _depthCasterStates.Add(renderer, caster = new DepthCaster(renderer));
            var model = renderer.Transform.WorldMatrix;
            var alpha = ResolveDepthAlpha(renderer.Material);
            var changed = caster.Revision == 0 || caster.Model != model ||
                caster.Displacement != renderer.Displacement ||
                !ReferenceEquals(caster.Mesh, renderer.Mesh) || caster.Alpha != alpha;
            if (renderer is SkinnedMeshRenderer skinned && !skinned.BoneMatrixSpan.SequenceEqual(caster.Bones))
            {
                if (caster.Bones.Length != skinned.BoneMatrixSpan.Length)
                    caster.Bones = new Matrix4x4[skinned.BoneMatrixSpan.Length];
                skinned.BoneMatrixSpan.CopyTo(caster.Bones);
                changed = true;
            }
            if (changed)
            {
                caster.Model = model; caster.Mesh = renderer.Mesh; caster.Alpha = alpha;
                caster.Displacement = renderer.Displacement;
                caster.Revision = ++_depthRevision;
            }
            _depthCasters.Add(caster);
            (caster.Animated ? _animatedDepthCasters : _staticDepthCasters).Add(caster);
        }
        if (!SameCasters(_staticSceneCasters, _staticDepthCasters))
        {
            _staticSceneRevision++;
            RememberCasters(_staticSceneCasters, _staticDepthCasters);
        }
        if (_depthCasterStates.Count > _depthCasters.Count * 2 + 64)
            foreach (var removed in _depthCasterStates.Keys.Where(r => r.IsDestroyed).ToArray())
                _depthCasterStates.Remove(removed);
    }

    private void DrawDepthCasters(IReadOnlyList<DepthCaster> casters, Matrix4x4 viewProjection, Shader shader)
    {
        shader.Bind();
        foreach (var caster in casters)
        {
            BindDepthAlpha(caster.Alpha, shader);
            DrawMeshGeometry(caster.Renderer, shader, caster.Model, viewProjection);
        }
    }

    private static void BindDepthAlpha(DepthAlpha alpha, Shader shader)
    {
        alpha.Texture.Bind(0, alpha.Sampler);
        shader.Set("uTexture", 0);
        shader.Set("uTextureTiling", alpha.Tiling);
        shader.Set("uTextureOffset", alpha.Offset);
        shader.Set("uAlpha", alpha.Alpha);
        shader.Set("uAlphaCutoff", alpha.Cutoff);
    }
}
