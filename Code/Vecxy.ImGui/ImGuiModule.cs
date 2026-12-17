using Autofac;
using ImGuiNET;
using Vecxy.Assets;
using Vecxy.Diagnostics;
using Vecxy.Input;
using Vecxy.Kernel;
using Vecxy.Rendering;
using Gui = ImGuiNET.ImGui;

namespace Vecxy.ImGui;

/// <summary>Optional desktop debug UI. Add its Definition to EngineLayer.additionalModules.</summary>
public sealed class ImGuiModule(IWindow window, IRenderOverlayStage overlays,
    IInputCaptureService capture, ImGuiRenderer renderer, ImGuiModule.Options options, IConfigProvider configs, IConfigEditor configEditor) : IModule, IModule.IUpdatable, IImGui
{
    public sealed class Options
    {
        public EKeyboardKey ToggleKey { get; init; } = EKeyboardKey.GraveAccent;
        public string MenuTitle { get; init; } = "Debug";
        public bool StandaloneWindow { get; init; }
    }

    public sealed class Definition(Options? options = null) : AModuleDefinition<ImGuiModule>
    {
        protected override IReadOnlyList<Type> Exports => [typeof(IImGui)];
        protected override void RegisterModule(ContainerBuilder builder)
        {
            builder.RegisterInstance(options ?? new Options());
            builder.RegisterType<ImGuiRenderer>().AsSelf().SingleInstance();
            builder.RegisterType<ImGuiModule>().AsSelf().SingleInstance();
        }
    }

    private readonly List<WindowEntry> _windows = [];
    private readonly ConfigPanel _configPanel = new(configs, configEditor);
    private readonly ImGuiCanvas _canvas = new();
    private IDisposable? _capture;
    private bool _visible, _initialized, _keyDown, _restoreCursor, _disposed;
    private float _delta = 1f / 60;

    public bool IsVisible
    {
        get => _visible;
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_visible == value) return;
            _visible = value;
            if (!_initialized) return;
            if (value)
            {
                _restoreCursor = window.IsCursorCaptured;
                _capture = capture.Acquire();
                window.SetCursorCaptured(false);
            }
            else
            {
                _capture?.Dispose();
                _capture = null;
                window.SetCursorCaptured(_restoreCursor);
            }
        }
    }

    public IImGuiWindow RegisterWindow(string title, Action<IImGuiCanvas> draw, bool visible = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(draw);
        if (_windows.Any(w => w.Title == title)) throw new ArgumentException($"Window '{title}' is already registered.", nameof(title));
        var entry = new WindowEntry(title, draw, visible, _windows);
        _windows.Add(entry);
        return entry;
    }

    public void OnInitialize()
    {
        if (_initialized) return;
        if (!options.StandaloneWindow) RegisterWindow("Configurations", _configPanel.Draw, visible: true);
        renderer.Initialize();
        renderer.MakeCurrent();
        renderer.DisableIniPersistence();
        window.KeyChanged += OnKey;
        overlays.RegisterOverlay(Draw);
        _initialized = true;
        if (_visible) { _visible = false; IsVisible = true; }
    }

    public void OnUpdate(float deltaTime) => _delta = deltaTime;

    private void OnKey(IWindow.KeyEvent key)
    {
        if (key.Key != (int)options.ToggleKey) return;
        if (key.IsPressed && !_keyDown) IsVisible = !IsVisible;
        _keyDown = key.IsPressed;
    }

    private void Draw()
    {
        renderer.BeginFrame(_delta);
        if (!_visible) { renderer.Render(); return; }
        if (!options.StandaloneWindow && Gui.BeginMainMenuBar())
        {
            try
            {
                Gui.TextUnformatted(options.MenuTitle);
                if (Gui.BeginMenu("Windows"))
                {
                    try
                    {
                        foreach (var entry in _windows.ToArray())
                            if (Gui.MenuItem(entry.Title, "", entry.IsVisible)) entry.IsVisible = !entry.IsVisible;
                    }
                    finally { Gui.EndMenu(); }
                }
                if (Gui.MenuItem("Close", options.ToggleKey.ToString())) IsVisible = false;
            }
            finally { Gui.EndMainMenuBar(); }
        }
        foreach (var entry in _windows.ToArray())
        {
            if (!entry.IsVisible) continue;
            Gui.SetNextWindowSize(new System.Numerics.Vector2(460, options.StandaloneWindow ? 370 : 570), ImGuiCond.FirstUseEver);
            Gui.SetNextWindowPos(new System.Numerics.Vector2(24, 48), ImGuiCond.FirstUseEver);
            var open = true;
            var draw = Gui.Begin(entry.Title, ref open);
            try
            {
                if (draw)
                {
                    _canvas.IsDrawing = true;
                    entry.Draw(_canvas);
                }
            }
            catch (Exception exception) { Logger.Error(exception, $"Debug window '{entry.Title}' failed."); }
            finally { _canvas.IsDrawing = false; Gui.End(); }
            if (options.StandaloneWindow && !open) IsVisible = false;
            else entry.IsVisible = open;
        }
        renderer.Render();
    }

    public void OnShutdown()
    {
        if (!_initialized) return;
        IsVisible = false;
        window.KeyChanged -= OnKey;
        overlays.UnregisterOverlay(Draw);
        _initialized = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        OnShutdown();
        _windows.Clear();
        renderer.Dispose();
        _disposed = true;
    }

    private sealed class WindowEntry(string title, Action<IImGuiCanvas> draw, bool visible, List<WindowEntry> owner) : IImGuiWindow
    {
        public string Title => title;
        public Action<IImGuiCanvas> Draw => draw;
        public bool IsVisible { get; set; } = visible;
        public void Dispose() => owner.Remove(this);
    }
}
