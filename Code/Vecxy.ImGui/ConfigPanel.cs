using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.RegularExpressions;
using Vecxy.Assets;

namespace Vecxy.ImGui;

/// <summary>One inspector for every loaded config; the asset system owns preview, reload and persistence.</summary>
internal sealed class ConfigPanel(IConfigProvider configs, IConfigEditor editor)
{
    private IConfigRef? _selected;
    private object? _draft;
    private int _version;
    private bool _dirty, _conflict;
    private string _status = "";

    public void Draw(IImGuiCanvas ui)
    {
        var all = configs.GetLoadedConfigs();
        if (all.Count == 0) { ui.Text("No configurations loaded."); return; }
        var index = Math.Max(0, all.ToList().FindIndex(c => c.Path == _selected?.Path));
        ui.Choice("Configuration", ref index, all.Select(c => c.Path).ToArray());
        var selected = all[index];
        if (!ReferenceEquals(_selected, selected)) Select(selected);
        if (_draft is null) { ui.Text(selected.LastError?.Message ?? "No valid configuration."); return; }
        if (_version != selected.Version)
        {
            if (_dirty) { _conflict = true; _status = "File changed externally. Revert to load it before applying your draft."; }
            else { Select(selected); _status = "Hot reloaded from disk."; }
        }
        ui.Text($"Apply writes: {editor.GetSavePath(selected)}");
        if (ui.Button("Apply"))
        {
            try
            {
                if (_conflict) throw new InvalidOperationException("File changed externally; Revert first.");
                configs.SaveConfig(selected, _draft);
                Select(selected);
                _status = "Saved YAML. Running configuration updated.";
            }
            catch (Exception exception) { _status = $"Save failed: {exception.Message}"; }
        }
        ui.SameLine();
        if (ui.Button("Revert")) { editor.RevertConfig(selected); Select(selected); _status = "Loaded current file values."; }
        ui.Text(_dirty ? "Unsaved draft (valid values preview live)" : "No pending changes");
        if (_status.Length > 0) ui.Text(_status);
        if (selected.LastError is { } error) ui.Text($"Reload error; keeping last valid values: {error.Message}");
        ui.Separator();
        if (DrawObject(ui, _draft, "", 0))
        {
            _dirty = true;
            try { editor.PreviewConfig(selected, _draft); _status = "Previewing. Apply saves this YAML."; }
            catch (Exception exception) { _status = $"Invalid draft; keeping last valid preview: {exception.GetBaseException().Message}"; }
        }
    }

    private void Select(IConfigRef selected)
    {
        // Switching inspectors releases the old unsaved preview rather than orphaning it.
        if (_selected is not null && !ReferenceEquals(_selected, selected) && _dirty) editor.RevertConfig(_selected);
        _selected = selected;
        _draft = selected.TryGetUntypedValue(out _) ? editor.CreateSnapshot(selected) : null;
        _version = selected.Version;
        _dirty = _conflict = false;
        _status = "";
    }

    private static bool DrawObject(IImGuiCanvas ui, object instance, string path, int depth)
    {
        if (depth > 12) { ui.Text("Maximum nesting reached."); return false; }
        var changed = false;
        foreach (var property in instance.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
                     .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0))
        {
            var key = path + property.Name;
            var value = property.GetValue(instance);
            if (DrawValue(ui, Label(property.Name) + "##" + key, key, property.PropertyType, ref value, depth, property.GetCustomAttribute<RangeAttribute>()))
            {
                property.SetValue(instance, value);
                changed = true;
            }
        }
        return changed;
    }

    private static bool DrawValue(IImGuiCanvas ui, string label, string key, Type type, ref object? value, int depth, RangeAttribute? range = null)
    {
        if (type == typeof(bool)) { var v = (bool)(value ?? false); if (!ui.Checkbox(label, ref v)) return false; value = v; return true; }
        if (type == typeof(int))
        {
            var v = (int)(value ?? 0);
            if (!(range is not null ? ui.Slider(label, ref v, Convert.ToInt32(range.Minimum), Convert.ToInt32(range.Maximum)) : ui.Number(label, ref v))) return false;
            value = v; return true;
        }
        if (type == typeof(float) || type == typeof(double))
        {
            var v = Convert.ToSingle(value ?? 0);
            if (!(range is not null ? ui.Slider(label, ref v, Convert.ToSingle(range.Minimum), Convert.ToSingle(range.Maximum)) : ui.Number(label, ref v))) return false;
            value = Convert.ChangeType(v, type); return true;
        }
        if (type == typeof(string)) { var v = (string?)value ?? ""; if (!ui.TextField(label, ref v, 4096)) return false; value = v; return true; }
        if (type.IsEnum)
        {
            var choices = Enum.GetNames(type);
            var v = Array.IndexOf(Enum.GetValues(type).Cast<object>().ToArray(), value);
            v = Math.Max(0, v);
            if (!ui.Choice(label, ref v, choices)) return false;
            value = Enum.Parse(type, choices[v]); return true;
        }
        if (value is IDictionary<string, string> dictionary)
        {
            if (!ui.Section(label, false)) return false;
            var changed = false;
            foreach (var name in dictionary.Keys.ToArray())
            {
                var renamed = name;
                if (ui.TextField("Key##" + key + "/key/" + name, ref renamed, 256) && renamed != name &&
                    !dictionary.ContainsKey(renamed) && !string.IsNullOrWhiteSpace(renamed))
                {
                    dictionary[renamed] = dictionary[name]; dictionary.Remove(name); return true;
                }
                var text = dictionary[name];
                if (ui.TextField(name + "##" + key + "/" + name, ref text, 4096)) { dictionary[name] = text; changed = true; }
                ui.SameLine();
                if (ui.Button("Remove##" + key + "/" + name)) { dictionary.Remove(name); changed = true; }
            }
            if (ui.Button("Add entry##" + key))
            {
                var name = "new-entry";
                for (var index = 1; dictionary.ContainsKey(name); index++) name = "new-entry-" + index;
                dictionary[name] = ""; changed = true;
            }
            return changed;
        }
        if (value is Array array)
        {
            if (!ui.Section(label, false)) return false;
            var changed = false;
            var elementType = type.GetElementType()!;
            for (var index = 0; index < array.Length; index++)
            {
                object? element = array.GetValue(index);
                if (!DrawValue(ui, $"[{index}]##{key}/{index}", $"{key}/{index}/", elementType, ref element, depth + 1)) continue;
                array.SetValue(element, index); changed = true;
            }
            if (ui.Button("Add item##" + key))
            {
                var replacement = Array.CreateInstance(elementType, array.Length + 1);
                Array.Copy(array, replacement, array.Length);
                replacement.SetValue(elementType == typeof(string) ? "" : Activator.CreateInstance(elementType), array.Length);
                value = replacement; return true;
            }
            ui.SameLine();
            if (array.Length > 0 && ui.Button("Remove last##" + key))
            {
                var replacement = Array.CreateInstance(elementType, array.Length - 1);
                Array.Copy(array, replacement, replacement.Length); value = replacement; return true;
            }
            return changed;
        }
        if (value is null)
        {
            ui.Text(label.Split("##")[0] + ": null");
            if (!type.IsAbstract && type.GetConstructor(Type.EmptyTypes) is not null && ui.Button("Create##" + key))
            { value = Activator.CreateInstance(type); return true; }
            if (type.IsArray && ui.Button("Create array##" + key)) { value = Array.CreateInstance(type.GetElementType()!, 0); return true; }
            return false;
        }
        if (type.IsClass || type.IsValueType)
            return ui.Section(label, false) && DrawObject(ui, value, key + "/", depth + 1);
        ui.Text(label + ": " + value);
        return false;
    }

    private static string Label(string name) => Regex.Replace(name, "(?<=[a-z0-9])([A-Z])", " $1");
}
