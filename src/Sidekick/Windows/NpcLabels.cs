using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using Sidekick.Localization;
using Sidekick.Npcs;
using Sidekick.Relay;

namespace Sidekick.Windows;

internal sealed class NpcLabels(IGameGui gui, NpcController controller, Configuration configuration)
{
    private readonly NpcGizmo gizmo = new(gui);

    internal void Draw()
    {
        if (controller.LoadingView is { } loading) Draw(loading);
        foreach (var actor in controller.Views) Draw(actor);
        foreach (var actor in controller.RemoteViews) Draw(actor);
        gizmo.Draw(controller.Placement);
    }

    private bool Project(Vector3 point, out Vector2 screen) => gui.WorldToScreen(point, out screen)
        && float.IsFinite(screen.X) && float.IsFinite(screen.Y);

    private void Draw(NpcView actor)
    {
        var head = actor.Label ?? actor.Transform.Position + Vector3.UnitY * (1.8f * actor.Transform.Scale);
        var hasHead = Project(head, out var screen);
        var list = ImGui.GetBackgroundDrawList();
        if (!actor.Ready && Project(actor.Transform.Position, out var feet))
        {
            if (!actor.ModelVisible && hasHead) Silhouette(list, screen, feet);
            Progress(list, feet, actor.Download);
        }
        if (!hasHead) return;
        var text = actor.RemoteName ?? configuration.Npcs.Find(n => n.Id == actor.Id)?.Name;
        if (text == null) return;
        var size = ImGui.CalcTextSize(text);
        var position = screen - new Vector2(size.X * 0.5f, size.Y + 4 * Ui.Scale);
        var pad = new Vector2(6, 2) * Ui.Scale;
        list.AddRectFilled(position - pad, position + size + pad, 0x98000000, 5 * Ui.Scale);
        list.AddText(position, 0xffffffff, text);
    }

    // Projected placeholder only. No extra game slot or foreign actor is needed
    // while waiting for the local library, relay or draw object.
    private static void Silhouette(ImDrawListPtr list, Vector2 top, Vector2 feet)
    {
        var down = (feet - top) / 100;
        var right = new Vector2(down.Y, -down.X);
        var unit = down.Length();
        if (unit < 0.15f || unit > ImGui.GetMainViewport().Size.Y / 100) return;
        Vector2 At(float x, float y) => top + right * x + down * y;
        const uint light = 0xffc7baab;
        const uint mid = 0xffae9f92;
        const uint dark = 0xff8e8074;
        void Band(float x0, float x1, float y, float x2, float x3, float bottom, uint color) =>
            list.AddQuadFilled(At(x0, y), At(x1, y), At(x3, bottom), At(x2, bottom), color);

        list.AddCircleFilled(At(0, 6), unit * 5.7f, light, 20);
        Band(-5, 5, 8, -3, 3, 13, light);
        Band(-3, 3, 12, -3.4f, 3.4f, 15, light);
        Band(-3.4f, 3.4f, 15, -12, 12, 18, light);
        Band(-12, 12, 18, -9, 9, 30, light);
        Band(-9, 9, 30, -7, 7, 39, mid);
        Band(-7, 7, 39, -10, 10, 50, mid);
        for (var side = -1; side <= 1; side += 2)
        {
            void Limb(float x, float y, float radius, float end, float bottom, float endRadius, uint color) =>
                Band(side * x - radius, side * x + radius, y, side * end - endRadius, side * end + endRadius, bottom, color);
            Limb(10, 18, 2, 14, 35, 2.4f, mid);
            Limb(14, 35, 2.4f, 16, 49, 1.5f, mid);
            Limb(16, 49, 1.5f, 16, 56, 1.8f, mid);
            Limb(5, 50, 5, 6, 73, 3.2f, dark);
            Limb(6, 73, 3.2f, 7, 80, 3.5f, dark);
            Limb(7, 80, 3.5f, 8, 96, 2, dark);
            Limb(8, 96, 2, 9, 100, 3.4f, dark);
        }
    }

    private static void Progress(ImDrawListPtr list, Vector2 feet, DownloadProgress? transfer)
    {
        var scale = Ui.Scale;
        var text = transfer == null ? Strings.NpcWorking : transfer.Label;
        var label = ImGui.CalcTextSize(text);
        var width = Math.Max(label.X + 14 * scale, (transfer == null ? 0 : 152) * scale);
        var start = feet + new Vector2(-width / 2, 7 * scale);
        var size = new Vector2(width, label.Y + 6 * scale);
        list.AddRectFilled(start, start + size, 0xe8231d18, 4 * scale);
        if (transfer is { Received: > 0 })
        {
            var pad = new Vector2(2 * scale);
            var fill = size - 2 * pad;
            fill.X *= transfer.Fraction;
            list.AddRectFilled(start + pad, start + pad + fill, 0xff956330, 2 * scale);
        }
        var pos = start + (size - label) / 2;
        list.AddText(pos + new Vector2(scale), 0xff000000, text);
        list.AddText(pos, 0xffffffff, text);
    }
}
