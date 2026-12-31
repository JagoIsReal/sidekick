using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Sidekick.Localization;

namespace Sidekick.Windows;

internal static class RuleTimingPanel
{
    internal static (int Activation, int Release) Draw(int activation, int? release = null)
    {
        var any = activation > 0 || release > 0;
        if (Ui.Section("Timing", Strings.RuleDelays, release.HasValue ? Strings.RuleDelayHelp : Strings.StatusDelayHelp,
                any ? FontAwesomeIcon.Eraser : null, Strings.ClearDelays))
        {
            activation = 0;
            if (release.HasValue) release = 0;
        }

        var labelWidth = Math.Max(ImGui.CalcTextSize(Strings.BeforeApply).X, ImGui.CalcTextSize(Strings.BeforeRelease).X);
        var unitWidth = ImGui.CalcTextSize(Strings.MinutesUnit).X + ImGui.CalcTextSize(Strings.SecondsUnit).X;
        var width = Math.Clamp((ImGui.GetContentRegionAvail().X - labelWidth - unitWidth - 4 * Ui.Gap) / 2,
            38 * Ui.Scale, 68 * Ui.Scale);
        int Row(string id, string label, int seconds)
        {
            ImGui.PushID(id);
            var x = ImGui.GetCursorPosX() + labelWidth + Ui.Gap;
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(label);
            ImGui.SameLine();
            ImGui.SetCursorPosX(x);
            var minutes = seconds / 60;
            var remainder = seconds % 60;
            ImGui.SetNextItemWidth(width);
            ImGui.InputInt($"{Strings.MinutesUnit}###Minutes", ref minutes, 0, 0);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(width);
            ImGui.InputInt($"{Strings.SecondsUnit}###Seconds", ref remainder, 0, 0);
            ImGui.PopID();
            return (int)Math.Min(int.MaxValue, Math.Max(0, minutes) * 60L + Math.Clamp(remainder, 0, 59));
        }
        return (Row("Enter", Strings.BeforeApply, activation),
            release.HasValue ? Row("Exit", Strings.BeforeRelease, release.Value) : 0);
    }

    internal static void Summary(int activation, int release = 0)
    {
        if (activation == 0 && release == 0) return;
        static string Duration(int seconds) => $"{seconds / 60}:{seconds % 60:00}";
        var parts = new List<string>();
        if (activation != 0) parts.Add(string.Format(Strings.Culture, Strings.ApplyAfter, Duration(activation)));
        if (release != 0) parts.Add(string.Format(Strings.Culture, Strings.ReleaseAfter, Duration(release)));
        Ui.Muted(string.Join(" - ", parts));
    }
}
