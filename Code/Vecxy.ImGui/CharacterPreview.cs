using System.Numerics;
using Vecxy.Animations;
using Vecxy.Prototypes;
using Vecxy.Scene;

namespace Vecxy.ImGui;

/// <summary>Character inspection controls, shared by project preview scenes.</summary>
public sealed class CharacterPreview(IPrototypes prototypes, IImGui gui, string prototype,
    string[] locations, Action<int> loadLocation, Action<bool> focus) : AComponent
{
    private IImGuiWindow? _window;
    private Character? _second;
    private string[] _clips = [];
    private int _clip, _location, _test;
    private int? _pendingLocation;
    private Vector3 _origin;
    private Quaternion _rotation = Quaternion.Identity;
    private float _time, _testTime;
    public Character Actor { get; private set; } = null!;
    public bool Paused { get; set; }
    public bool Loop { get; set; } = true;
    public float Speed { get; set; } = 1;
    public float NormalizedTime => _time;
    public int Location => _location;
    public int TestCase => _test;
    public IReadOnlyList<string> Clips => _clips;

    public override void Start()
    {
        _window = gui.RegisterWindow("Character", Draw, visible: true);
        focus(false);
    }

    public void Place(Vector3 position, Quaternion rotation)
    {
        Actor?.SceneObject?.Destroy();
        _second?.SceneObject?.Destroy();
        _origin = position; _rotation = rotation;
        Actor = prototypes.Instantiate<Character>(prototype, new ScenePrototypeContext
            { Scene = SceneInstance, Position = position, Rotation = rotation });
        _clips = Actor.Model.Animations.Select(a => a.Name).ToArray();
        _clip = Math.Clamp(_clip, 0, Math.Max(0, _clips.Length - 1));
        if (Actor.Animator is { } animator)
        {
            animator.Speed = 0;
            var initial = Array.IndexOf(_clips, animator.GetCurrentState());
            if (_time == 0 && initial >= 0) _clip = initial;
            animator.Play(_clips[_clip]);
        }
        _second = null;
        SetTestCase(_test);
        Seek(_time);
    }

    public void SelectClip(int index)
    {
        if (index < 0 || index >= _clips.Length) throw new ArgumentOutOfRangeException(nameof(index));
        _clip = index; _time = 0;
        Actor.Play(_clips[index]);
        Actor.Animator!.Speed = 0;
        Seek(0);
    }

    public void Seek(float time)
    {
        _time = Math.Clamp(time, 0, 1);
        Actor.Animator?.Seek(Math.Min(_time, MathF.BitDecrement(1f)));
    }

    public void SelectLocation(int index)
    {
        if (index < 0 || index >= locations.Length) throw new ArgumentOutOfRangeException(nameof(index));
        _pendingLocation = index;
    }

    public void SetTestCase(int index)
    {
        if (index is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(index));
        _test = index; _testTime = 0;
        Actor.Transform.WorldPosition = _origin;
        Actor.Transform.WorldRotation = _rotation;
        if (index == 1 && Array.IndexOf(_clips, "walk") is var walk && walk >= 0) SelectClip(walk);
        if (index == 3 && _second is null)
        {
            _second = prototypes.Instantiate<Character>(prototype, new ScenePrototypeContext
            {
                Scene = SceneInstance, Position = _origin + Vector3.Transform(Vector3.UnitX * 1.2f, _rotation),
                Rotation = _rotation
            });
        }
        if (_second is not null) _second.SceneObject!.Enabled = index == 3;
    }

    public override void Update(float deltaTime)
    {
        if (_pendingLocation is { } location)
        {
            _pendingLocation = null;
            loadLocation(location);
            _location = location;
        }
        if (Paused) return;
        var step = deltaTime * Speed;
        if (Actor.Animator is not null)
        {
            var duration = Actor.Model.GetAnimation(_clips[_clip]).Duration;
            var time = duration > 0 ? _time + step / duration : 0;
            if (Loop) time %= 1;
            else if (time >= 1) { time = 1; Paused = true; }
            Seek(time);
        }
        _testTime += step;
        if (_test == 1)
        {
            var offset = MathF.Sin(_testTime * .7f) * .8f;
            Actor.Transform.WorldPosition = _origin + Vector3.Transform(Vector3.UnitZ * offset, _rotation);
            Actor.Transform.WorldRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY,
                MathF.Cos(_testTime * .7f) >= 0 ? 0 : MathF.PI) * _rotation;
        }
        else if (_test == 2)
            Actor.Transform.WorldRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, _testTime * .7f) * _rotation;
    }

    private void Draw(IImGuiCanvas ui)
    {
        ui.Text(Actor.SceneObject!.Name);
        var location = _location;
        if (ui.Choice("Scene", ref location, locations)) SelectLocation(location);
        var test = _test;
        if (ui.Choice("Test", ref test, ["In place", "Walk", "Turn", "Two characters"])) SetTestCase(test);
        ui.Separator();
        if (_clips.Length > 0)
        {
            var clip = _clip;
            if (ui.Choice("Animation", ref clip, _clips)) SelectClip(clip);
            var paused = Paused;
            if (ui.Checkbox("Pause", ref paused)) Paused = paused;
            ui.SameLine();
            var loop = Loop;
            if (ui.Checkbox("Loop", ref loop)) Loop = loop;
            var speed = Speed;
            if (ui.Slider("Speed", ref speed, .1f, 2)) Speed = speed;
            var time = _time;
            if (ui.Slider("Time", ref time, 0, 1)) { Paused = true; Seek(time); }
            if (ui.Button("Restart")) { Seek(0); Paused = false; }
        }
        ui.Separator();
        if (ui.Button("Full body")) focus(false);
        ui.SameLine();
        if (ui.Button("Face")) focus(true);
        ui.Text("WASD / Shift / Mouse   |   ~ Menu");
    }

    public override void OnDestroy() => _window?.Dispose();
}
