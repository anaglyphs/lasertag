# Menu ownership and copy

See [Main menu structure](Main%20Menu/README.md) for controller composition, shared forms, and binding lifetimes.

- **Gate** owns permission access, unsupported-device acknowledgement, and the operator password gate.
- **Connection** owns discovery, hosting, joining, disconnecting, network/Bluetooth warnings, and alignment progress during connection.
- **Settings** owns headset graphics, diagnostics, and operator provisioning. The debug submenu intentionally includes host-only mesh visibility controls that affect everyone.
- **Game** owns maps, matches, editing, alignment settings, and map/alignment errors.

## Where to edit the UI

| Change | Start here |
| --- | --- |
| Reusable controls, navigation and input | [Anaglyph.Menu](../../Menu). Controls expose USS classes for the game to style. |
| Player typography | [LaserTagRuntimeTheme.tss](LaserTagRuntimeTheme.tss) sets [Audiowide Regular](../../../Resources/Fonts/Audiowide-Regular%20SDF.asset) for player overlays, including the phone camera. [MainMenu.uss](Main%20Menu/MainMenu.uss) uses [Delta Ray](../../../Resources/Fonts/DeltaRay%20SDF.asset) for menu actions and titles, with DINish Expanded and Zector fallbacks. Menu prose uses Audiowide at 18px and console logs use [JetBrains Mono Regular](../../../Resources/Fonts/JetBrainsMono-Regular.ttf) at 18px. Operator keeps its DINish faces. |
| Interaction sounds and touch visibility | `LaserTagRuntimeTheme.tss`, `Resources/LaserTagTouchTheme.tss` and `Sounds/UI Sounds.asset` |
| Common control styles and panel colors | [LaserTagStyle.uss](LaserTagStyle.uss) |
| Title, hosting and session status | [ConnectionHomePage.uxml](Main%20Menu/Connection/ConnectionHomePage.uxml), [ConnectionHostSettingsPage.uxml](Main%20Menu/Connection/ConnectionHostSettingsPage.uxml) and [ConnectionMenu.uxml](Main%20Menu/Connection/ConnectionMenu.uxml) |
| Player match pages | [PlayerMatchSettingsPage.uxml](Main%20Menu/Game/PlayerMatchSettingsPage.uxml) and [PlayerMatchPlayingPage.uxml](Main%20Menu/Game/PlayerMatchPlayingPage.uxml) |
| Settings | [SettingsMenu.uxml](Main%20Menu/Settings/SettingsMenu.uxml) and [SettingsHomePage.uxml](Main%20Menu/Settings/SettingsHomePage.uxml) |
| Shared headers, Gate, Secrets and phone overlay | [MainMenu.uss](Main%20Menu/MainMenu.uss) |
| Shared map and match forms | [Shared/Game](Shared/Game/README.md) |
| Desktop tabs, split views, device list and popups | [OperatorStyle.uss](../Operator/OperatorStyle.uss) |
| Match placement palette | [GameMatchObjectsPage.uxml](Main%20Menu/Game/GameMatchObjectsPage.uxml) and [GameMenu.uss](Main%20Menu/Game/GameMenu.uss) |
| Map catalog editor palette | [MapEditorPalette.uxml](../MapEditor/MapEditorPalette.uxml) and its matching stylesheet |

Open the page's UXML in UI Builder. Select an element and use **Inlined Styles**
for changes specific to it. Keep shared styles, interaction states and device
overrides in the corresponding USS. An inline value takes priority over those rules.
Select **Laser Tag Touch Theme** and resize the canvas to check phone layouts.

The phone overlay copies the sheets from `MainMenu.uxml` for its menu and camera actions.

## Editing words

Menu text uses Unity Localization. Open **Window > Asset Management > Localization Tables**, then select `GateMenu`, `ConnectionMenu`, `SettingsMenu`, `GameMenu`, `HUDMenu`, `OperatorMenu`, `SecretsMenu`, or `PaletteMenu`. English is the initial locale. The collections live in `Assets/Anaglyph/LaserTag/Localization`.

Static text binds to an entry in UXML. Edit the table entry rather than adding a second `text`, `label`, or `title` value. Keys are stable identifiers: do not rename them when revising the sentence or rearranging the page. Custom `NavHeader` bindings target its `Title` property.

Dynamic text uses Smart Strings. `SettingsHomePage.uxml` contains a complete named-variable example: the `version` entry is `Version: {version}`, the UXML declares the variable, and `SettingsMenu` supplies its value through `MenuCopy.SetVariable`. Bindings update when the variable or selected locale changes.

State-dependent text (discovery, map actions, permission results, alignment status) is selected by key through `MenuCopy`. Formatted entries such as `maps.current` and `maps.aligning` use positional Smart String arguments; translators can reorder them. Keep complete sentences in entries instead of concatenating sentence fragments in C#.

Argument meanings:

| Entry | Arguments |
| --- | --- |
| `version` | named `version`: game version |
| `session.relay` | 0: host's room code |
| `error.build-details` | 0: host version, 1: local version |
| `provisioning.host`, `provisioning.host-locked` | 0: configured host address |
| `maps.current`, `maps.aligning` | 0: map name |
| `maps.row*` | 0: map name, 1: localized age |
| `age.minutes`, `age.hours`, `age.days` | 0: elapsed units |
| `match.round` | 0: current round, 1: total rounds |

Map policy returns stable `blocker.*` keys (or null when allowed). The coordinator resolves those keys for presentation. Log-only diagnostics and programmer exceptions remain in C#.

## Messages and errors

Each menu binds its presenter to an `AlertPage` directly under its `NavView`.
`AlertPresenter` queues messages and suppresses duplicate IDs. `MenuAlerts` routes
netcode errors to the Connection menu. Game and the operator map panel have their
own queues. Gate uses `AlertPresenter` directly.

## Localization and verification

The Localization package brings Addressables. English tables are preloaded, and initialization is synchronous for the project's native desktop/Quest targets so early controller lookups have their text. Build Addressables content when making a player build. Adding other languages requires translations and font coverage; there is no runtime language picker in this pass. Use Localization Scene Controls for editor previews, or `LocalizationSettings.SelectedLocale` for runtime switching.

`MenuPresentationTests` checks UXML bindings, named-variable updates, pseudo-locale refresh, radio-choice behavior, error ownership, queue preservation, and dismissal. The existing map workflow tests also check that copy keys do not change action eligibility. Editor checks do not establish Quest interaction, clean-install permission behavior, or multiplayer timing.
