using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Sidekick.Localization;
using Sidekick.Npcs;

namespace Sidekick.Windows;

internal sealed class NpcPanel(ConfigurationStore store, NpcController controller)
{
    // Existing design presets remain usable in the library.
    private static readonly NpcSource[] Sources = [NpcSource.Self, NpcSource.Chara, NpcSource.Mcdf];
    private readonly FileDialogManager picker = new();
    private Guid? editing;
    private Guid? saving;
    private string name = "";
    private string defaultName = "";
    private string? nameFormat;
    private NpcSource? source;
    private string path = "";
    private bool typingPath;
    private bool focusPath;
    private string search = "";
    private Guid searchOwner;
    private string? language;

    private static FontAwesomeIcon Icon(NpcSource kind) => kind switch
    {
        NpcSource.Self => FontAwesomeIcon.User,
        NpcSource.Chara => FontAwesomeIcon.File,
        NpcSource.Mcdf => FontAwesomeIcon.FileArchive,
        _ => FontAwesomeIcon.Tshirt,
    };

    private static string SourceName(NpcSource kind) => kind switch
    {
        NpcSource.Self => Strings.NpcCopy,
        NpcSource.Chara => "Anamnesis (.chara)",
        _ => "MCDF (.mcdf)",
    };

    private static bool Button(string id, FontAwesomeIcon icon, string help, bool primary = false) =>
        Ui.IconButton(id, icon, help, primary, hoverHelp: false);

    internal void CancelEdit() => controller.Placement?.Finish(false);

    internal void Draw()
    {
        picker.Draw();
        Ui.Intro(Strings.NpcIntro);
        if (saving.HasValue && !controller.Busy)
        {
            if (controller.Saved == saving) editing = null;
            saving = null;
        }
        var library = store.Value.Npcs;
        var views = controller.Views;
        var remote = controller.RemoteViews;
        var count = views.Length + remote.Length;
        var placing = controller.Placement != null;
        if (Ui.Section("Npc", editing == null ? Strings.NpcLibrary :
                editing == Guid.Empty ? Strings.NpcNew : Strings.NpcRename,
                action: editing == null ? FontAwesomeIcon.Plus : null, actionHelp: Strings.NpcNew,
                actionEnabled: store.CanSave && !controller.Busy && !placing))
        {
            editing = Guid.Empty;
            name = path = "";
            nameFormat = null;
            typingPath = focusPath = false;
            source = null;
        }
        if (controller.Error != null) Ui.Wrapped(controller.Error);
        if (saving.HasValue)
        {
            ImGui.TextUnformatted(name.Trim());
            Ui.Muted(Strings.NpcWorking);
            return;
        }
        if (editing != null)
        {
            Editor();
            return;
        }

        if (library.Count > 0)
        {
            ImGui.BeginDisabled(placing);
            Library(library, views);
            ImGui.EndDisabled();
            if (editing != null) return;
        }
        if (controller.Busy) Ui.Muted(Strings.NpcWorking);
        if (count > 0) Scene(library, views, count);
        if (controller.RelayConnection == null) return;

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        RelayPanel.Status(controller);
        if (remote.Length != 0) Ui.Muted(string.Format(Strings.Culture, Strings.RelayGuests,
            string.Join(", ", remote.Select(v => v.RemoteName))));
    }

    private static float RoomForButtons(int count) =>
        Math.Max(1, ImGui.GetContentRegionAvail().X - count * (ImGui.GetFrameHeight() + Ui.Gap));

    private static void RightAlignButtons(int count)
    {
        var x = ImGui.GetCursorPosX() + RoomForButtons(count) + Ui.Gap;
        ImGui.SameLine();
        ImGui.SetCursorPosX(x);
    }

    private void Scene(List<NpcPreset> library, NpcView[] views, int count)
    {
        var placing = controller.Placement != null;
        ImGui.Spacing();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted($"{Strings.NpcScene}   {count}");
        RightAlignButtons(views.Length > 0 ? 2 : 1);
        ImGui.BeginDisabled(placing || views.Any(v => !v.Ready));
        if (Button("Npc.RefreshScene", FontAwesomeIcon.Sync, Strings.NpcRefreshScene)) controller.RefreshScene();
        ImGui.EndDisabled();
        if (views.Length > 0)
        {
            ImGui.SameLine();
            ImGui.BeginDisabled(placing);
            if (Ui.IconButton("Npc.Clear", FontAwesomeIcon.Eraser, Strings.NpcClear)) controller.Dismiss();
            ImGui.EndDisabled();
        }
        ImGui.Separator();
        if (views.Length == 0) return;

        // Reserve room for all three tools and both edit actions, even when idle.
        // Every name and animation picker keeps the same width as the scene changes.
        var width = SceneFieldWidth(ImGui.GetContentRegionAvail().X, ImGui.GetFrameHeight(), Ui.Gap, ImGui.GetFontSize());
        var first = true;
        foreach (var preset in library)
        {
            var view = views.FirstOrDefault(v => v.Id == preset.Id);
            if (view.Id == Guid.Empty) continue;
            if (!first) ImGui.Separator();
            first = false;
            ImGui.Spacing();
            ImGui.PushID($"Scene.{view.Id:N}");
            SceneActor(preset.Name, view, width);
            ImGui.PopID();
            ImGui.Spacing();
        }
    }

    internal static float SceneFieldWidth(float available, float button, float gap, float font) =>
        Math.Max(1, MathF.Floor(Math.Min(22 * font, available - 5 * (button + gap))));

    private void SceneActor(string label, NpcView view, float width)
    {
        var draft = controller.Placement;
        var editingThis = draft?.Id == view.Id;
        if (editingThis && draft is { Tool: NpcTool.Scale })
            label = $"{label}   {MathF.Round(draft.Preview.Scale * 100)} %";
        NameLabel(label, width);
        if (!view.Ready)
        {
            ImGui.SameLine();
            Ui.Muted(Strings.NpcWorking);
            return;
        }

        RightAlignButtons(editingThis ? 5 : 4);
        ImGui.BeginDisabled(draft != null && !editingThis);
        TransformTools(view, editingThis ? draft : null);
        ImGui.EndDisabled();
        Animations(view, width);
        if (view.MissingProfile) Ui.Muted(Strings.NpcNoProfile);
    }

    private static void NameLabel(string label, float width)
    {
        ImGui.Dummy(new Vector2(width, ImGui.GetFrameHeight()));
        var start = ImGui.GetItemRectMin();
        var draw = ImGui.GetWindowDrawList();
        draw.PushClipRect(start, ImGui.GetItemRectMax(), true);
        draw.AddText(start + new Vector2(0, ImGui.GetStyle().FramePadding.Y), ImGui.GetColorU32(ImGuiCol.Text), label);
        draw.PopClipRect();
        if (ImGui.CalcTextSize(label).X > width) Ui.Tooltip(label);
    }

    private void Library(List<NpcPreset> library, NpcView[] views)
    {
        var row = ImGui.GetFrameHeightWithSpacing();
        if (ImGui.BeginChild("###Npc.Library", new Vector2(0, Math.Min(library.Count, 5) * row + 2 * Ui.Gap), false))
        {
            foreach (var preset in library.ToArray())
            {
                ImGui.PushID(preset.Id.ToString("N"));
                var active = views.Any(v => v.Id == preset.Id);
                ImGui.BeginDisabled(!active && controller.Busy);
                if (Button("Place", active ? FontAwesomeIcon.Times : FontAwesomeIcon.MapMarkerAlt,
                    active ? Strings.NpcRemove : Strings.NpcPlace, active))
                {
                    if (active) controller.Dismiss(preset.Id);
                    else controller.Place(preset);
                }
                ImGui.EndDisabled();
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.PushFont(UiBuilder.IconFont);
                ImGui.TextUnformatted(Icon(preset.Source).ToIconString());
                ImGui.PopFont();
                ImGui.SameLine();
                NameLabel(preset.Name, RoomForButtons(2));
                ImGui.SameLine();
                ImGui.BeginDisabled(!store.CanSave || controller.Busy);
                if (Button("Rename", FontAwesomeIcon.PencilAlt, Strings.NpcRename))
                {
                    editing = preset.Id;
                    name = preset.Name;
                    nameFormat = null;
                }
                ImGui.SameLine();
                ImGui.BeginDisabled(active);
                if (Ui.CtrlIconButton("Delete", FontAwesomeIcon.Trash, Strings.NpcDelete)) controller.Delete(preset);
                ImGui.EndDisabled();
                ImGui.EndDisabled();
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
    }

    private void TransformTools(NpcView current, NpcPlacement? edit)
    {
        void Tool(NpcTool tool, FontAwesomeIcon icon, string label)
        {
            if (Button($"Npc.Tool.{tool}", icon, label, edit?.Tool == tool))
                controller.EditPlacement(current, tool);
        }

        Tool(NpcTool.Move, FontAwesomeIcon.ArrowsAlt, Strings.NpcPosition);
        ImGui.SameLine();
        Tool(NpcTool.Rotate, FontAwesomeIcon.RedoAlt, Strings.NpcRotation);
        ImGui.SameLine();
        Tool(NpcTool.Scale, FontAwesomeIcon.ExpandArrowsAlt, Strings.NpcScale);
        ImGui.SameLine();
        if (edit != null)
        {
            if (Button("Npc.Apply", FontAwesomeIcon.Check, Strings.NpcConfirm, true)) edit.Finish(true);
            ImGui.SameLine();
            if (Button("Npc.Restore", FontAwesomeIcon.Times, Strings.NpcRestore)) edit.Finish(false);
        }
        else if (Button("Npc.Here", FontAwesomeIcon.Crosshairs, Strings.NpcHere)) controller.MoveHere(current);
    }

    private void Editor()
    {
        if (nameFormat != Strings.NpcDefaultName)
        {
            nameFormat = Strings.NpcDefaultName;
            defaultName = NpcPreset.NextName(store.Value.Npcs, nameFormat, editing);
        }
        ImGui.SetNextItemWidth(-2 * ImGui.GetFrameHeightWithSpacing() - Ui.Gap);
        ImGui.InputTextWithHint("###Npc.Name", defaultName, ref name, 193);
        var enter = ImGui.IsItemFocused() && ImGui.IsKeyPressed(ImGuiKey.Enter);
        ImGui.SameLine();
        var trimmed = string.IsNullOrWhiteSpace(name) ? defaultName : name.Trim();
        var creating = editing == Guid.Empty;
        var file = path.Trim().Trim('"');
        var valid = NpcPreset.ValidName(trimmed) && (!creating || NpcPreset.HasAppearance(source, file));
        ImGui.BeginDisabled(!valid);
        if ((Button("Npc.Save", FontAwesomeIcon.Check, Strings.NpcSave, true) || enter) && valid)
        {
            if (creating && source is { } selected)
            {
                saving = Guid.NewGuid();
                name = trimmed;
                controller.Save(new NpcPreset(saving.Value, trimmed, selected), file);
            }
            else if (store.Value.Npcs.FirstOrDefault(p => p.Id == editing) is { } original)
            {
                controller.Rename(original, trimmed);
                if (!store.SaveFailed) editing = null;
            }
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (Button("Npc.Cancel", FontAwesomeIcon.Times, Strings.Cancel)) editing = null;
        if (!creating || editing == null) return;
        foreach (var option in Sources)
        {
            if (option != NpcSource.Self) ImGui.SameLine();
            if (Ui.IconButton($"Npc.Source.{option}", Icon(option), SourceName(option), source == option) && source != option)
            {
                source = option;
                path = "";
                typingPath = focusPath = false;
            }
        }
        if (source is null or NpcSource.Self) return;
        ImGui.SameLine();
        if (Button("Npc.Open", FontAwesomeIcon.FolderOpen, Strings.NpcBrowse))
            Browse();
        ImGui.SameLine();
        if (string.IsNullOrEmpty(path) || typingPath)
        {
            ImGui.SetNextItemWidth(-1);
            if (focusPath) { ImGui.SetKeyboardFocusHere(); focusPath = false; }
            ImGui.InputTextWithHint("###Npc.Path", SourceName(source.Value), ref path, 2048);
            typingPath = !ImGui.IsItemDeactivated() && (typingPath || ImGui.IsItemActive());
        }
        else
        {
            if (Button("Npc.EditPath", FontAwesomeIcon.PencilAlt, Strings.Edit)) focusPath = typingPath = true;
            ImGui.SameLine();
            ImGui.TextUnformatted(Path.GetFileName(path.Trim().Trim('"')));
            Ui.Tooltip(path);
        }
    }

    private void Browse()
    {
        var directory = store.Value.NpcImportDirectory;
        picker.OpenFileDialog(Strings.NpcBrowse, source == NpcSource.Mcdf ? ".mcdf" : ".chara",
            SelectFile, selectionCountMax: 1, startPath: Directory.Exists(directory) ? directory : null, isModal: true);
    }

    internal void SelectFile(bool accepted, List<string> files)
    {
        if (!accepted || files is not [var file]) return;
        path = file;
        typingPath = focusPath = false;
        var directory = Path.GetDirectoryName(file);
        if (string.IsNullOrEmpty(directory) || directory == store.Value.NpcImportDirectory) return;
        store.Value.NpcImportDirectory = directory;
        store.Save();
    }

    private void Animations(NpcView view, float width)
    {
        if (language != Strings.Culture.Name)
        {
            language = Strings.Culture.Name;
            controller.RefreshEmotes();
        }
        var preview = view.Pose is { } pose ? $"/cpose {pose}" :
            view.Emote == 0 ? null : controller.Emotes.FirstOrDefault(e => e.Id == view.Emote).Name;
        ImGui.SetNextItemWidth(width);
        AnimationPicker(view, preview);
        RightAlignButtons(3);
        ImGui.BeginDisabled(preview == null);
        if (Button("Npc.Play", FontAwesomeIcon.Play, Strings.NpcPlay))
            controller.Play(view.Id, view.Emote, view.Pose);
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (Button("Npc.Stop", FontAwesomeIcon.Stop, Strings.NpcStop)) controller.ResetAnimation(view.Id);
        ImGui.SameLine();
        ImGui.BeginDisabled(view.Emote == 0);
        if (Button("Npc.Loop", FontAwesomeIcon.Retweet, view.Looping ? Strings.NpcLoopOff : Strings.NpcLoopOn, view.Looping))
            controller.SetLoop(view.Id, !view.Looping);
        ImGui.EndDisabled();
    }

    private void AnimationPicker(NpcView view, string? preview)
    {
        if (!Ui.BeginCombo("Npc.Animation", preview ?? Strings.NpcAnimation)) return;
        if (searchOwner != view.Id)
        {
            searchOwner = view.Id;
            search = "";
        }
        if (ImGui.IsWindowAppearing())
        {
            controller.RefreshEmotes();
            ImGui.SetKeyboardFocusHere();
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("###Npc.Search", Strings.NpcAnimation, ref search, 128);
        for (var n = 1; n <= view.PoseCount; n++) Option(0, n, $"/cpose {n}");
        foreach (var (id, label) in controller.Emotes) Option(id, null, label);
        ImGui.EndCombo();

        void Option(uint id, int? pose, string label)
        {
            if (!label.Contains(search, StringComparison.OrdinalIgnoreCase)) return;
            if (!ImGui.Selectable($"{label}###Npc.Anim.{id}.{pose}", view.Emote == id && view.Pose == pose)) return;
            controller.Play(view.Id, id, pose);
        }
    }
}
