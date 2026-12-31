# Sidekick

A compact Dalamud toolkit for Final Fantasy XIV, with chat and roleplay utilities.

## Features

- **Chat mentions:** Color messages that mention your character's first or last name, or your saved keywords. Automatic name detection ignores your own messages. Keywords can apply to one character or all characters. Works with the native chat and Chat 2.
- **Focus:** Keep nearby or selected players readable while dimming other messages. Choose the channels, range in yalms, participants, and opacity.
- **Poses:** Switch directly to a numbered `/cpose` for your current posture.
- **NPCs:** Copy your character or import a trusted MCDF or Anamnesis `.chara`. Leave the name blank for an automatic name. Place NPCs with the map pin, move, rotate or resize them in the scene, and search for emotes or poses. Add a private relay in Settings to share temporary scenes. Mod sharing is off by default.
- **Glamourer rules** apply outfits, Force Wetness, or both based on weather, online status, Eorzea day or night, flying, swimming, diving, mounts, or locations. Each effect restores its previous state independently and respects manual changes.
- **Penumbra rules:** Enable, disable, or toggle mods, select a variant, or change a single option. Choose a collection and Redraw mode. Early application can prepare outdoor housing mods during loading.
- **Status rules:** Set your online status at login or when conditions match. To switch from New Adventurer to Online, choose **At login**, filter **Online status** to **New Adventurer**, and set the target to **Online**.

Rule modules support Account-wide rules and character profiles identified by full name and home world. Character rules take priority over Account rules.

All three rule types support an optional activation delay. Penumbra and Glamourer also support a removal delay. For example, keep a rain effect for five minutes after the weather clears. If it rains again, the effect stays active.

Choose **All (AND)** or **At least one (OR)** for weather and activities. A rule can trigger when it rains or when you swim, including underwater. All three rule modules follow local weather overrides from Weatherman. Location, time and online status filters still apply. Deleting rules and resetting settings require **Ctrl + click**.

Use the gear at the right of the tab bar to switch between English and French. Chat appearance changes apply to new messages.

To host a relay, download [Sidekick Relay for Windows x64](https://github.com/JagoIsReal/sidekick/releases/latest/download/Sidekick-Relay-win-x64.zip). Share your invitation privately and send the optional password separately.

## Commands

| Command | Action |
| --- | --- |
| `/sidekick` or `/sk` | Open Sidekick. |
| `/sk focus` | Toggle Focus. |
| `/sk focus on` | Enable Focus. |
| `/sk focus off` | Disable Focus. |
| `/sk cpose N` | Select pose N, starting at 1. |

The **Commands** tab contains the full command reference. `/sidekick` accepts the same arguments as `/sk`.

## Installation

Requires Dalamud. Add this URL in **Dalamud Settings → Experimental → Custom Plugin Repositories**, then install Sidekick from `/xlplugins`:

```text
https://github.com/JagoIsReal/sidekick/releases/latest/download/repo.json
```

Chat 2 is optional. Glamourer and Penumbra are required only for their respective rule modules.
