using System.Numerics;
using ImGuiNET;
using Gui = ImGuiNET.ImGui;

namespace Vecxy.ImGui;

internal sealed class ImGuiCanvas : IImGuiCanvas
{
    internal bool IsDrawing { get; set; }
    private void Check() { if (!IsDrawing) throw new InvalidOperationException("Controls can only be drawn inside an ImGui window callback."); }
    public void Text(string text) { Check(); Gui.PushTextWrapPos(0); try { Gui.TextUnformatted(text); } finally { Gui.PopTextWrapPos(); } }
    public void Separator() { Check(); Gui.Separator(); }
    public void SameLine() { Check(); Gui.SameLine(); }
    public bool Button(string label) { Check(); return Gui.Button(label); }
    public bool Checkbox(string label, ref bool value) { Check(); return Gui.Checkbox(label, ref value); }
    public bool Slider(string label, ref float value, float minimum, float maximum) { Check(); return Gui.SliderFloat(label, ref value, minimum, maximum, "%.5g"); }
    public bool Slider(string label, ref int value, int minimum, int maximum) { Check(); return Gui.SliderInt(label, ref value, minimum, maximum); }
    public bool Number(string label, ref float value, float step = 0.1f) { Check(); return Gui.InputFloat(label, ref value, step, 0, "%.6g"); }
    public bool Number(string label, ref int value, int step = 1) { Check(); return Gui.InputInt(label, ref value, step); }
    public bool TextField(string label, ref string value, uint maximumLength = 256) { Check(); return Gui.InputText(label, ref value, maximumLength); }
    public bool Color(string label, ref Vector4 value) { Check(); return Gui.ColorEdit4(label, ref value); }
    public bool Choice(string label, ref int selected, string[] choices) { Check(); return Gui.Combo(label, ref selected, choices, choices.Length); }
    public bool Section(string label, bool initiallyOpen = true) { Check(); return Gui.CollapsingHeader(label, initiallyOpen ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None); }
}
