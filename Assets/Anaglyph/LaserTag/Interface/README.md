# Menu ownership and copy

See [Main menu structure](Main%20Menu/README.md) for controller composition, shared forms, and binding lifetimes.

- **Gate** owns permission access, unsupported-device acknowledgement, and the operator password gate.
- **Connection** owns discovery, hosting, joining, disconnecting, network/Bluetooth warnings, and alignment progress during connection.
- **Settings** owns headset graphics, diagnostics, and operator provisioning. The debug submenu intentionally includes host-only mesh visibility controls that affect everyone.
- **Game** owns maps, matches, editing, alignment settings, and map/alignment errors.

## Editing words

All runtime UXML documents use Unity Localization. Open **Window > Asset Management > Localization Tables**, then select `GateMenu`, `ConnectionMenu`, `SettingsMenu`, `GameMenu`, `HUDMenu`, `OperatorMenu`, or `PaletteMenu`. English is the initial locale. The collections live in `Assets/Anaglyph/LaserTag/Localization`.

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

Do not subscribe a panel to every `UserErrors` event. `MenuErrorPresenter` filters by the explicit `UserErrorArea`, queues distinct messages, suppresses duplicates while pending, and retains the queue when its visual tree is rebound. Normal producers use `RaiseLocalized`; raw `Raise` is available for external messages.

The Connection panel owns Bluetooth and network availability warnings. Its home page has one contextual internet warning for internet hosting.

## Localization and verification

The Localization package brings Addressables. English tables are preloaded, and initialization is synchronous for the project's native desktop/Quest targets so early controller lookups have their text. Build Addressables content when making a player build. Adding other languages requires translations and font coverage; there is no runtime language picker in this pass. Use Localization Scene Controls for editor previews, or `LocalizationSettings.SelectedLocale` for runtime switching.

`MenuPresentationTests` checks UXML bindings, named-variable updates, pseudo-locale refresh, radio-choice behavior, error ownership, queue preservation, and dismissal. The existing map workflow tests also check that copy keys do not change action eligibility. Editor checks do not establish Quest interaction, clean-install permission behavior, or multiplayer timing.
