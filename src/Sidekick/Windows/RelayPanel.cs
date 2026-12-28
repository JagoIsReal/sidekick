using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Sidekick.Localization;
using Sidekick.Npcs;
using Sidekick.Relay;

namespace Sidekick.Windows;

internal sealed class RelayPanel(ConfigurationStore store, NpcController controller)
{
    private Guid? editing;
    private string name = "";
    private string invitation = "";
    private string password = "";
    private bool forgetPassword;
    private bool mods;
    private bool invalid;

    internal void Draw()
    {
        var entries = store.Value.Relays;
        if (Ui.Section("Relay", Strings.RelayTitle, Strings.RelayHelp, FontAwesomeIcon.Plus, Strings.RelayAdd,
            entries.Count < 32 && store.CanSave)) Edit(null);
        Status(controller);
        if (editing != null) Editor(entries);
        foreach (var address in entries.ToArray())
        {
            ImGui.PushID(address.Id.ToString("N"));
            var selected = controller.RelayConnection?.Address.Id == address.Id;
            var active = selected && controller.RelayConnection?.Status is RelayStatus.Connecting or RelayStatus.Connected or RelayStatus.Failed;
            if (Ui.IconButton("Connect", active ? FontAwesomeIcon.Unlink : FontAwesomeIcon.Plug,
                active ? Strings.RelayDisconnect : Strings.RelayConnect, active))
                controller.Connect(active ? null : address);
            ImGui.SameLine();
            ImGui.BeginDisabled(!store.CanSave || active);
            if (Ui.IconButton("Edit", FontAwesomeIcon.PencilAlt, Strings.Edit)) Edit(address);
            ImGui.SameLine();
            if (Ui.CtrlIconButton("Delete", FontAwesomeIcon.Trash, Strings.Remove))
            {
                if (selected) controller.Connect(null);
                if (editing == address.Id) editing = null;
                entries.Remove(address);
                store.Save();
                if (store.SaveFailed) entries.Add(address);
            }
            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.TextUnformatted(address.Name);
            Ui.Tooltip(address.Address);
            if (address.Mods)
            {
                ImGui.SameLine();
                Ui.Muted(Strings.RelayMods);
            }
            ImGui.PopID();
        }
    }

    internal static void Status(NpcController controller)
    {
        var client = controller.RelayConnection;
        if (client == null) return;
        var state = client.Status switch
        {
            RelayStatus.Denied => Strings.RelayDenied,
            RelayStatus.PasswordRequired => Strings.RelayPasswordRequired,
            RelayStatus.Failed => Strings.RelayFailed,
            RelayStatus.Connected => string.Format(Strings.Culture, Strings.RelayConnected, client.Latest?.Reply.Peers ?? 0),
            _ => Strings.RelayConnecting,
        };
        Ui.Wrapped($"{client.Address.Name} - {state}");
        if (client.TransferFailed) Ui.Wrapped(Strings.RelayFilesError);
        else if (client.Transferring) Ui.Muted(Strings.RelayTransfer);
    }

    private void Edit(RelayAddress? address)
    {
        editing = address?.Id ?? Guid.Empty;
        name = address?.Name ?? "";
        invitation = "";
        password = "";
        forgetPassword = false;
        invalid = false;
        mods = address?.Mods ?? false;
    }

    private void Editor(List<RelayAddress> entries)
    {
        var existing = entries.Find(a => a.Id == editing);
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("###Relay.Name", Strings.RelayName, ref name, 193);
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("###Relay.Invitation", existing?.Address ?? Strings.RelayInvitation, ref invitation, 1024,
            ImGuiInputTextFlags.Password);
        var remembered = existing?.PasswordCredential != null && !forgetPassword;
        ImGui.SetNextItemWidth(remembered ? -ImGui.GetFrameHeight() - Ui.Gap : -1);
        ImGui.InputTextWithHint("###Relay.Password", remembered ? Strings.RelayPasswordSaved : Strings.RelayPassword,
            ref password, Protocol.MaxPasswordBytes + 1, ImGuiInputTextFlags.Password);
        if (remembered)
        {
            ImGui.SameLine();
            if (Ui.IconButton("Relay.ForgetPassword", FontAwesomeIcon.Eraser, Strings.RelayForgetPassword))
            {
                forgetPassword = true;
                password = "";
            }
        }
        ImGui.Checkbox($"{Strings.RelayMods}###Relay.Mods", ref mods);
        Ui.Help("Relay.Mods", Strings.RelayModsHelp);
        if (mods) Ui.Wrapped(Strings.RelayModsHelp);
        ImGui.BeginDisabled(existing != null && controller.RelayConnection?.Address.Id == existing.Id &&
            controller.RelayConnection.Status is RelayStatus.Connecting or RelayStatus.Connected or RelayStatus.Failed);
        if (Ui.IconButton("Relay.Save", FontAwesomeIcon.Save, Strings.RelaySave, true))
        {
            try
            {
                var value = RelayAddress.Parse(name, invitation, mods, existing, password, forgetPassword);
                invalid = value == null || entries.Any(a => a.Id != editing &&
                    (a.Name.Equals(value.Name, StringComparison.OrdinalIgnoreCase) || a.Address == value.Address));
                if (!invalid && value != null)
                {
                    if (existing == null) entries.Add(value);
                    else entries[entries.IndexOf(existing)] = value;
                    store.Save();
                    if (store.SaveFailed)
                    {
                        if (existing == null) entries.Remove(value);
                        else entries[entries.IndexOf(value)] = existing;
                    }
                    else { editing = null; invitation = password = ""; }
                }
            }
            catch (System.Security.Cryptography.CryptographicException) { invalid = true; }
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (Ui.IconButton("Relay.Cancel", FontAwesomeIcon.Times, Strings.Cancel)) { editing = null; invitation = password = ""; }
        if (invalid) Ui.Wrapped(Strings.RelayInvalid);
    }
}
