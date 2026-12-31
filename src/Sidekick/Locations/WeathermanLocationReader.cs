using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace Sidekick.Locations;

// Weatherman 2.5.0.10 can change the rendered weather without changing WeatherManager.
// Only rule evaluation needs this view. The relay continues to read the game directly.
internal sealed class WeathermanLocationReader(ILocationReader game, IDalamudPluginInterface plugin, IPluginLog log)
    : ILocationReader
{
    private readonly ICallGateSubscriber<bool> custom = plugin.GetIpcSubscriber<bool>("Weatherman.IsWeatherCustom");
    private readonly ICallGateSubscriber<byte> displayed = plugin.GetIpcSubscriber<byte>("Weatherman.GetDisplayedWeather");
    private bool connected;
    private bool reportedError;

    public bool IsTransitioning => game.IsTransitioning;

    public LocationSnapshot? Read()
    {
        var current = game.Read();
        if (current is null) return null;

        try
        {
            if (!custom.HasFunction || !displayed.HasFunction) return current;
            var active = custom.InvokeFunc();
            var id = active ? displayed.InvokeFunc() : (byte)0;
            if (!connected)
            {
                log.Information("Sidekick rules connected to Weatherman. Weather override active = {Active}.", active);
                connected = true;
            }
            reportedError = false;
            // Zero is unknown and Weatherman uses 255 for no selection.
            return id is > 0 and < byte.MaxValue
                ? current with { WeatherId = id, WeatherFromWeatherman = true }
                : current;
        }
        catch (Exception ex)
        {
            // The provider can unload between the availability check and the call.
            if (!reportedError)
                log.Warning("Sidekick could not read Weatherman ({ErrorType}). Using game weather.", ex.GetType().Name);
            reportedError = true;
            return current;
        }
    }
}
