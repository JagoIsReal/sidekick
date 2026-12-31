namespace Sidekick.Mods;

internal sealed record ModOptionGroup(string Name, bool Single, IReadOnlyList<string> Choices);

public enum OptionAction { Select, Enable, Disable, Toggle }

public sealed record ModOption(string Group, string Choice, OptionAction Action)
{
    internal bool Valid => !string.IsNullOrWhiteSpace(Group) && !string.IsNullOrWhiteSpace(Choice)
        && !Group.Any(char.IsControl) && !Choice.Any(char.IsControl) && Enum.IsDefined(Action);

    internal bool Matches(ModOptionGroup? group) => group != null && group.Name == Group
        && group.Single == (Action == OptionAction.Select) && group.Choices.Contains(Choice, StringComparer.Ordinal);

    internal ModState? Apply(ModState baseline, IReadOnlyList<ModOptionGroup> groups)
    {
        if (!Valid || !groups.Any(Matches)) return null;
        var choices = baseline.Options.GetValueOrDefault(Group)?.ToList() ?? [];
        if (Action == OptionAction.Select)
            choices = [Choice];
        else
        {
            var wasSelected = choices.Contains(Choice, StringComparer.Ordinal);
            var select = Action == OptionAction.Enable || Action == OptionAction.Toggle && !wasSelected;
            if (select && !wasSelected) choices.Add(Choice);
            else if (!select) choices.RemoveAll(c => c == Choice);
        }
        var options = new Dictionary<string, IReadOnlyList<string>>(baseline.Options, StringComparer.Ordinal)
        {
            [Group] = choices.ToArray(),
        };
        return baseline with { Options = options };
    }
}
