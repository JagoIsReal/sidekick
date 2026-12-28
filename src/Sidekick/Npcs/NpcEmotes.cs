using Dalamud.Game;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using Sidekick.Localization;
using Sidekick.Poses;

namespace Sidekick.Npcs;

// Called only from the framework update. The UI receives plain IDs and localized labels.
internal sealed class NpcEmotes(IDataManager data, IUnlockState unlocks)
{
    internal (uint Id, string Name)[] Read()
    {
        var language = Strings.Culture.TwoLetterISOLanguageName == "fr" ? ClientLanguage.French : ClientLanguage.English;
        return data.GetExcelSheet<Emote>(language)
            .Where(Available)
            .Select(e => (e.RowId, Name: $"{e.Name.ExtractText()}  {e.TextCommand.Value.Command.ExtractText()}"))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private bool Available(Emote e) =>
        e.RowId is > 0 and <= ushort.MaxValue && !e.Name.IsEmpty &&
        e.TextCommand.RowId != 0 && e.TextCommand.ValueNullable is { } command &&
        !command.Command.IsEmpty && !GameCpose.IsChangePose(command) &&
        e.ActionTimeline.Count > 0 && e.ActionTimeline[0].RowId is > 0 and <= ushort.MaxValue &&
        e.ActionTimeline[0].IsValid && unlocks.IsEmoteUnlocked(e);

    // Re-check the current character even for replay of a previously selected entry.
    internal bool Unlocked(uint id) => data.GetExcelSheet<Emote>().GetRowOrDefault(id) is { } row && Available(row);

    internal static bool CanPlay(uint emote, int? pose, Func<uint, bool> unlocked) =>
        pose.HasValue ? emote == 0 && pose is > 0 and <= byte.MaxValue :
        emote is > 0 and <= ushort.MaxValue && unlocked(emote);
}
