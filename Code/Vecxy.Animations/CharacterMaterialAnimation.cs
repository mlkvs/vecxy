using System.Numerics;
using Vecxy.Rendering;
using Vecxy.Scene;

namespace Vecxy.Animations;

/// <summary>Applies Blender's baked shader UV channels to each model instance's own materials.</summary>
public sealed class CharacterMaterialAnimation : AComponent
{
    public sealed class Binding
    {
        public int Node { get; set; } = -1;
        public List<Target> Targets { get; set; } = [];
    }

    public sealed class Target
    {
        public int Node { get; set; } = -1;
        public int Primitive { get; set; }
    }

    private readonly record struct Channel(Transform Source, Material[] Materials);
    private readonly Channel[] _channels;
    private readonly Dictionary<Material, (Vector2 Scale, Vector2 Offset)> _previous = [];

    public CharacterMaterialAnimation(ModelInstance instance, IEnumerable<Binding> bindings)
    {
        _channels = bindings.Select(binding => new Channel(instance.GetNode(binding.Node).Transform,
            binding.Targets.Select(target =>
            {
                var source = instance.Model.Nodes[target.Node];
                if (source.MeshIndex is not { } mesh || target.Primitive < 0 ||
                    target.Primitive >= instance.Model.Meshes[mesh].Primitives.Count)
                    throw new InvalidDataException("Invalid character material animation target.");
                var owner = instance.GetNode(target.Node);
                var renderer = instance.Model.Meshes[mesh].Primitives.Count == 1
                    ? owner.GetComponent<MeshRenderer>()
                    : owner.Children.Single(child => child.Name == $"{source.Name} Primitive {target.Primitive}")
                        .GetComponent<MeshRenderer>();
                return (renderer ?? throw new InvalidDataException("Missing character material renderer.")).Material;
            }).Distinct().ToArray())).ToArray();
    }

    public override void LateUpdate(float deltaTime) => Apply();

    /// <summary>Also useful after explicit animation sampling or a paused preview.</summary>
    public void Apply()
    {
        foreach (var channel in _channels)
        {
            var scale = new Vector2(channel.Source.LocalScale.X, channel.Source.LocalScale.Y);
            var offset = new Vector2(channel.Source.LocalPosition.X, channel.Source.LocalPosition.Y);
            foreach (var material in channel.Materials)
            {
                if (_previous.TryGetValue(material, out var previous) && previous == (scale, offset))
                    continue;
                material.SetTextureTransform("uTexture", scale, offset);
                _previous[material] = (scale, offset);
            }
        }
    }
}
