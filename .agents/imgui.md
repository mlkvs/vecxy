# ImGui module

`Code/Vecxy.ImGui` — optional desktop debug UI, independent of `Vecxy.Editor` and `Vecxy.Engine`.
The public application API contains no Dear ImGui/Silk types. The current backend is
Dear ImGui via the pinned ImGui.NET 1.90.8.1 and Silk.NET 2.23.0 packages already used by the editor.
`Vecxy.Editor` now references this module for its shared renderer implementation.

## Connect

Reference `Code/Vecxy.ImGui/Vecxy.ImGui.csproj`. Add
`new ImGuiModule.Definition()` to `EngineLayer.Definition(additionalModules: [...])`.
Options configure `ToggleKey` (default `GraveAccent`, the ~/` key) and `MenuTitle`.
The module targets the desktop OpenGL/Silk Window backend; exclude it from Android registrations/references.

Inject `Vecxy.ImGui.IImGui`. Register a window once, then dispose its registration when its owner unloads:

```csharp
private float _speed = 2.5f;
private bool _invincible;
private IImGuiWindow? _debug;

void Initialize(IImGui gui)
{
    _debug = gui.RegisterWindow("Player", ui =>
    {
        ui.Text("Changes take effect immediately.");
        ui.Slider("Speed", ref _speed, 0, 20);
        ui.Checkbox("Invincible", ref _invincible);
        if (ui.Button("Reset")) _speed = 2.5f;
    });
}

void Unload() => _debug?.Dispose();
```

The module supplies window chrome, close buttons and a top Windows menu. `visible: true`
selects a window initially; `IImGui.IsVisible` controls the entire overlay.
Window visibility and positions remain in memory across overlay toggles, not across launches.
Titles must be unique. Dispose a registration before registering the same title again.

## Controls and ownership

`IImGuiCanvas` provides Text, Separator, SameLine, Button, Checkbox, float/int Slider and Number,
TextField, RGBA Color, Choice and Section. Editable controls return whether their ref value changed.
A Section is a collapsible header; draw its body when it returns true. No Begin/End pairing is required.
Use unique labels per window (`Label##unique-id` hides the suffix). Text is always unformatted.
Only use the canvas during its callback on the main/render thread. Do not retain it or draw from Update.
Callbacks are isolated: one failing window is logged without preventing the other windows from drawing.

Opening the overlay releases the cursor and acquires an independent modal input lease. Closing restores
the previous cursor capture state. Input leases compose with document UI capture; releasing a tool's lease
does not clear another owner's capture. The document UI continues layout/render/animations while modal
input is captured, cancels existing pointer gestures, and drains keyboard/text events to prevent clicks or
text entering the game behind a debug window. Input processing resumes after the overlay closes.

The backend consumes events every rendered frame, including while hidden, so stale text/wheel input
cannot accumulate. Its native renderer is shared as implementation code with the editor; do not install
both EditorModule and ImGuiModule in the same engine layer (each currently owns its own UI context).

## Configuration inspector

The module registers a Configurations window using IConfigProvider and IConfigEditor from AssetsModule.
It discovers all loaded ConfigRef instances, edits an isolated snapshot, and previews validated changes.
Apply uses IConfigProvider.SaveConfig; Revert releases the preview and reloads current file values.
The asset system owns YAML serialization, source-project discovery, user overrides and hot reload.
A changed source file conflicts with a dirty draft; the inspector requires Revert before applying it.

Debug desktop builds emit VecxySourceProject metadata. When that project is present, SaveConfig writes
into its Assets directory. Otherwise it uses LocalApplicationData/<applicationId>/<asset path>.
AssetsModule.Options.ConfigSourceDirectory and ConfigOverridesDirectory can explicitly select these roots.
Config file watchers also work with VPack-backed assets. Source configs take precedence over user overrides
when a source checkout is available. These portable-save paths still require end-to-end testing.

Rendering effects derived from APostProcessEffect<T> support SetSettings(settings) for a live runtime
override and ClearSettingsOverride() to return to asset/default settings. SetSettings validates initial
values; callers must preserve valid values when mutating the supplied object.
