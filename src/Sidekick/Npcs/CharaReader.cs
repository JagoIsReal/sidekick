using System.Text.Json;
using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace Sidekick.Npcs;

internal static class CharaReader
{
    private static readonly string[] Slots = ["HeadGear", "Body", "Hands", "Legs", "Feet", "Ears", "Neck", "Wrists", "RightRing", "LeftRing"];
    private static readonly string[] Races = ["Hyur", "Elezen", "Lalafell", "Miqote", "Roegadyn", "AuRa", "Hrothgar", "Viera"];
    private static readonly string[] Tribes = ["Midlander", "Highlander", "Wildwood", "Duskwight", "Plainsfolk", "Dunesfolk",
        "SeekerOfTheSun", "KeeperOfTheMoon", "SeaWolf", "Hellsguard", "Raen", "Xaela", "Helion", "Lost", "Rava", "Veena"];

    // Anamnesis can write either enum names or numbers. Missing sections in partial files
    // retain the captured appearance, including the other weapon and the two dye channels.
    internal static void Apply(NpcLook look, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || look.Customize is null ||
            root.TryGetProperty("ModelType", out var model) && model.ValueKind != JsonValueKind.Null && model.GetUInt32() != 0)
            throw new InvalidDataException();

        var changed = false;
        byte Read(string key, byte fallback, string[]? names = null, int start = 0)
        {
            if (!root.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
                return fallback;
            changed = true;
            if (value.ValueKind == JsonValueKind.Number) return value.GetByte();
            if (value.ValueKind == JsonValueKind.String && byte.TryParse(value.GetString(), out var number)) return number;
            var text = value.GetString()?.Replace("'", "").Replace(" ", "");
            var index = Array.FindIndex(names ?? [], n => n.Equals(text, StringComparison.OrdinalIgnoreCase));
            if (index < 0) throw new InvalidDataException();
            return checked((byte)(index + start));
        }

        var c = new CustomizeData();
        look.Customize.CopyTo(c.Data);
        c.Race = Read("Race", c.Race, Races, 1);
        c.Tribe = Read("Tribe", c.Tribe, Tribes, 1);
        c.Sex = Read("Gender", c.Sex, ["Masculine", "Feminine"]);
        c.BodyType = Read("Age", c.BodyType, ["Normal", "Unknown", "Old", "Young"], 1);
        c.Height = Read("Height", c.Height);
        c.Face = Read("Head", c.Face);
        c.Hairstyle = Read("Hair", c.Hairstyle);
        if (root.TryGetProperty("EnableHighlights", out var highlights) && highlights.ValueKind != JsonValueKind.Null)
        {
            changed = true;
            c.Highlights = highlights.ValueKind == JsonValueKind.Number ? highlights.GetByte() != 0 : highlights.GetBoolean();
        }
        c.SkinColor = Read("Skintone", c.SkinColor);
        c.EyeColorRight = Read("REyeColor", c.EyeColorRight);
        c.HairColor = Read("HairTone", c.HairColor);
        c.HighlightsColor = Read("Highlights", c.HighlightsColor);
        if (root.TryGetProperty("FacialFeatures", out var features) && features.ValueKind != JsonValueKind.Null)
        {
            changed = true;
            c.Data[12] = features.ValueKind == JsonValueKind.Number ? features.GetByte() : Features(features.GetString()!);
        }
        c.TattooColor = Read("LimbalEyes", c.TattooColor);
        c.Eyebrows = Read("Eyebrows", c.Eyebrows);
        c.EyeColorLeft = Read("LEyeColor", c.EyeColorLeft);
        // Anamnesis stores these fields together with their high-bit options.
        c.Data[16] = Read("Eyes", c.Data[16]);
        c.Nose = Read("Nose", c.Nose);
        c.Jaw = Read("Jaw", c.Jaw);
        c.Data[19] = Read("Mouth", c.Data[19]);
        c.LipColorFurPattern = Read("LipsToneFurPattern", c.LipColorFurPattern);
        c.MuscleMass = Read("EarMuscleTailSize", Read("MuscleTone", c.MuscleMass));
        c.TailShape = Read("TailEarsType", c.TailShape);
        c.BustSize = Read("Bust", c.BustSize);
        c.Data[24] = Read("FacePaint", c.Data[24]);
        c.FacePaintColor = Read("FacePaintColor", c.FacePaintColor);
        look.Customize = c.Data.ToArray();

        foreach (var slot in Slots.Concat(["MainHand", "OffHand"]))
        {
            if (!root.TryGetProperty(slot, out var item) || item.ValueKind == JsonValueKind.Null) continue;
            changed = true;
            var id = item.GetProperty("ModelBase").GetUInt16();
            var variant = item.TryGetProperty("ModelVariant", out var v) ? v.GetUInt16() : (ushort)0;
            var first = item.TryGetProperty("DyeId", out var a) ? a.GetByte() : (byte)0;
            var second = item.TryGetProperty("DyeId2", out var b) ? b.GetByte() : (byte)0;
            var index = Array.IndexOf(Slots, slot);
            if (index >= 0)
                look.Equipment[index] = new EquipmentModelId { Id = id, Variant = checked((byte)variant), Stain0 = first, Stain1 = second }.Value;
            else
                look.Weapons[slot == "MainHand" ? 0 : 1] = new WeaponModelId
                {
                    Id = item.GetProperty("ModelSet").GetUInt16(),
                    Type = id,
                    Variant = variant,
                    Stain0 = first,
                    Stain1 = second,
                }.Value;
        }
        if (!changed) throw new InvalidDataException();
        look.Validate();
    }

    private static byte Features(string flags)
    {
        string[] names = ["First", "Second", "Third", "Fourth", "Fifth", "Sixth", "Seventh", "LegacyTattoo"];
        byte mask = 0;
        foreach (var part in flags.Split(',', StringSplitOptions.TrimEntries))
        {
            if (part == "None") continue;
            var bit = Array.FindIndex(names, n => n.Equals(part, StringComparison.OrdinalIgnoreCase));
            if (bit < 0) throw new InvalidDataException();
            mask |= (byte)(1 << bit);
        }
        return mask;
    }
}
