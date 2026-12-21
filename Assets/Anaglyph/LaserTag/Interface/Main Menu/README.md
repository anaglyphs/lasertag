# Main menu structure

The central document in `Menu.prefab` is 400 × 400. Its first tab uses one
`NavView` for Connect, manual joins, hosting, progress and Match. Match keeps
Connect as its back destination. The header button, controller Back and a
committed back swipe all disconnect from the match root. Settings and closing
the menu keep the session. After leaving a host, Search again or closing the
menu resumes discovery.

Both tabs share one XR layer 1 cm behind the panel. The top 8 pixels overlap
the panel, leaving a 48-pixel target. Walking behind the menu hides the tabs
and reveals Secrets on the back of Connect, Match and Settings. The gate,
hand palette and touchscreens hide both the XR tabs and Secrets.

## Ownership

| Owner | Responsibility |
| --- | --- |
| `MainMenuController` | Menu input, tab selection, centered placement, opening and closing, and the flight to the hand. |
| `GateMenu` | Permission/password access, limited-support acknowledgement, and the single decision about panel visibility. |
| `SessionDiscoveryController` | Discovery activity and automatic pinned-host connection/retry policy. |
| `ConnectionMenu` | Connection forms, discovery/session/alignment progress, and connectivity warnings. |
| `ConnectionConnectivityMonitor` | Connectivity polling, Bluetooth state, and Android settings launch. It reports state; the menu chooses presentation. |
| `GameMenu` | Match/editing navigation, user actions, and composition of shared game binders. |
| `SettingsMenu` | Graphics, diagnostics, console visibility, and operator provisioning controls. |
| `MenuErrorPresenter` | An area-specific error queue that survives hiding and rebinding. |

Game policies remain in `LaserTagMapCoordinator`, `MatchReferee`, and related gameplay
systems. The menus submit requests and display eligibility/blocker messages.

## Shared forms and platform pages

XR and Operator own their page layouts. The headset's map pages live in `Game/`;
`OperatorMapsPage` and `OperatorMapSettingsPage` live beside `OperatorMenu`. The
map editing pages contain layout settings. Spaces are renamed in their catalog row.
The operator cannot edit a map's objects; its map settings page says so.

`../Shared/Game` contains the reusable sections and their binders:

- `MapCatalog` / `MapPickerBinder`: saved-map selection, creation, loading, and deletion.
- `CatalogRows`: the one row used for spaces and maps: load, edit, delete, and renaming in place.
- `MapNameField` / `MapNameBinder`: current-map naming and its blocker message.
- `MatchSettingsBinder`: match form values and callbacks.

A binder receives its section root, so field names are local to that instance.
Page controllers choose the sections to instantiate, coordinate presentation, call
`Refresh`, and dispose their bindings. See `../Shared/Game/README.md` for the reuse
contract. Gameplay requests still go to the existing coordinator.

`MapManagerUI` retains the prefab's operator-mode setting and picker instance; it
shows every space with its maps and exposes space creation only to the operator. Game and Operator explicitly call
`Bind` after preparing their buttons and `Unbind` when disabled.

Headset-only `MapProbeBinder` owns probing. `PaletteMenu` presents the object palette.

`../Shared/MenuErrorPage.uxml` is used by Connection, Game, and the operator map panel.
Shared sections retain their localization keys when filenames or locations change.

## Binding and visibility lifetimes

Switching tabs hides inactive trees with `display: none`. Closing a panel hides it through `UIToolkitPanelXRSetup`; it does not disable the
document or controller. Logical visibility and input can end before a closing
animation finishes rendering. Gate remains the single owner of those decisions.

Controllers bind the current visual tree on enable and remove UI callbacks on disable.
`Anaglyph.Menu.UIEventBindings` pairs anonymous button/value handlers with cleanup;
named callbacks are explicitly unregistered. Match and editing binders are disposed
by their owner. `UIQuery.Require<T>` reports missing named controls consistently.

The map picker preserves selection across bindings. The headset probe binder cancels
its pending operation on disposal; an old completion cannot update a replacement tree. Connection polling
and the operator's refresh loop also end with their enabled lifetime. Error queues
have a longer lifetime: unbinding removes their view, while destruction disposes the queue's subscriptions.

Each `NavView` owns its direct-child `NavPage` elements and modal priorities. Space
settings and map editing are separate pages in the parent view. Temporarily presenting
an error preserves the originating page and any active tag measurement.

## Copy and verification

See `../README.md` for localization tables, Smart String arguments, and error ownership.
`MenuPresentationTests` covers localization, errors, and return navigation.
`MenuBindingLifetimeTests` covers disposing and rebinding controls on a surviving tree.
`MapMenuCompositionTests` covers platform composition, isolated alignment fields,
localization, and independent bindings for repeated sections.
Editor tests do not establish Quest permission dialogs, Android settings launch,
physical tag measurement, or multiplayer connection/alignment timing.


## Alignment references and simulator startup

Switching prerequisites are based on the map's reference state, not its preferred method's name. A map with no tags or saved anchors can establish its first reference, even when it contains objects. When references already exist, adding a reference for another method requires alignment to the existing frame. The setup action explains this requirement before enabling registration. A device that cannot recover the references must use a capable headset to add the new reference; simulation does not rebase the original map.

Editor XR simulation restores the most recently used saved map before automatic hosting. It does not rely on native-anchor discovery to select a saved map. Real headset startup still uses the physical-space probe, and operator startup retains its own map-selection policy.

The size measurement tool retains the map ID, because map reads return detached snapshots. Reading another snapshot or changing size does not cancel measurement; replacing or unloading the map does.
