using System.Numerics;

namespace Vecxy.ImGui;

/// <summary>Register windows once; the module draws them and adds them to its Windows menu.</summary>
public interface IImGui
{
    bool IsVisible { get; set; }
    IImGuiWindow RegisterWindow(string title, Action<IImGuiCanvas> draw, bool visible = false);
}

/// <summary>Dispose the registration when its owner unloads. Visibility survives closing the menu.</summary>
public interface IImGuiWindow : IDisposable
{
    string Title { get; }
    bool IsPinned { get; set; }
    bool IsVisible { get; set; }
}

/// <summary>Immediate controls. Call only within a registered draw callback, on the main thread.
/// Each editable control returns true when its value changes. Labels must be unique within a window;
/// append ##id for an invisible identifier. No backend types are exposed.</summary>
public interface IImGuiCanvas
{
    void Text(string text);
    void Separator();
    void SameLine();
    bool Button(string label);
    bool Checkbox(string label, ref bool value);
    bool Slider(string label, ref float value, float minimum, float maximum);
    bool Slider(string label, ref int value, int minimum, int maximum);
    bool Number(string label, ref float value, float step = 0.1f);
    bool Number(string label, ref int value, int step = 1);
    bool TextField(string label, ref string value, uint maximumLength = 256);
    bool Color(string label, ref Vector4 value);
    bool Choice(string label, ref int selected, string[] choices);
    bool Section(string label, bool initiallyOpen = true);
}
