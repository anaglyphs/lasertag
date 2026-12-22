# Shared game forms

Both the headset and the desktop operator instantiate these templates. Each menu
owns its navigation and decides which actions are available.

| Template | Responsibility |
| --- | --- |
| `GameMatchSettingsPage` | `MatchSettingsBinder` reads the match form. The headset also offers object setup. |
| `GameMatchPlayingPage` | Shows the score and Stop button during play. |
| `MapCatalogPage` | Provides the header and layout around the `MapCatalog` section. |
| `MapCatalog` | `MapManagerUI` binds `MapPickerBinder` to `map-catalog-section`. Only the operator can create spaces. |
| `MapNameField` | `MapNameBinder` binds to `map-name-section` and commits the current map name on focus loss. |

Use `MatchSettings.uss` for the match form and `MapCatalog.uss` for the lists and
actions. The headset's loaded-space list also uses `CatalogRows` and the catalog styles.

## Binding

Query the section inside its owning page so repeated names stay local. Configure
button press behavior before binding. Dispose callbacks on disable and bind the
new tree on enable. Refreshes preserve edits in progress.

Space editing loads the space and turns its row into a name field until focus leaves.
Loading a map selects its space. Deleting a space opens a confirmation alert without
loading it. The picker checks the space ID and deletion eligibility again on confirmation.

## Platform pages

The headset opens on Match. `MatchObjectsBinder` shows which bases and flags are
missing and lets the player place them. The hidden map pages retain `MapProbeBinder`
and `LoadedSpaceMapsBinder`. The operator uses `MatchStartWarningsBinder` to report
missing objects and `OperatorMapSettingsPage` for map settings.
