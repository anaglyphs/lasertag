# Main menu structure

The central document in `Menu.prefab` is 400 × 448. Its first tab uses one
`NavView` for Connect, manual joins, hosting, progress and Match. Match keeps
Connect as its back destination. The header button, controller Back and a
committed back swipe all disconnect from the match root. Settings and closing
the menu keep the session. After leaving a host, Search again or closing the
menu resumes discovery.

The two tabs share the main XR layer and touch area. They sit flush below
the 400 × 400 content area in a 48-pixel row. Walking behind the menu hides
the tabs and reveals Secrets on the back of Connect, Match and Settings.
The gate, hand palette and touchscreens hide both the XR tabs and Secrets.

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
| `MenuAlerts` | An area-specific error queue that survives hiding and rebinding. |

## Pages and styles

`MainMenu.uxml` hosts `ConnectionMenu` and `SettingsMenu`. The session page in
`ConnectionMenu` contains `GameMenu`. Its match settings and scoreboard are shared
with the desktop operator. The headset's object setup page doubles as a hand palette.

The headset's `maps-nav` still contains the loaded-space list, catalog and map editor.
There is no player-facing entry to this section. The operator reaches the same
`MapCatalogPage` from its Maps tab and uses `OperatorMapSettingsPage` for naming.

See [UI ownership](../README.md#where-to-edit-the-ui) for stylesheet locations and
[shared game forms](../Shared/Game/README.md) for the binding rules.

## Binding and visibility lifetimes

Switching tabs hides inactive trees. Closing the panel through `UIToolkitPanelXRSetup`
keeps the document and controller enabled. Input can stop before the closing animation ends.

Controllers bind the current tree on enable and release callbacks on disable.
`UIQuery.Require<T>` finds named controls. `UIEventBindings` tracks button and value
callbacks for disposal. The probe binder cancels outstanding work on disposal.
Alert queues survive rebinding and release their subscriptions on destruction.

Each `NavView` owns its direct child pages and modal priorities. Dismissing an alert
returns to the page underneath.

## Verification

`MenuPresentationTests` covers localization, errors and return navigation.
`MenuBindingLifetimeTests` covers disposal and rebinding on a surviving tree.
`MapMenuCompositionTests` covers the shared catalog and platform controls.
`GameMenuTests`, `MainMenuControllerTests` and `TouchThemeTests` cover the menu layout,
tab behavior and touch visibility. Physical tracking and permission prompts still
need device checks.

## Alignment references and simulator startup

Switching prerequisites are based on the map's reference state, not its preferred method's name. A map with no tags or saved anchors can establish its first reference, even when it contains objects. When references already exist, adding a reference for another method requires alignment to the existing frame. The setup action explains this requirement before enabling registration. A device that cannot recover the references must use a capable headset to add the new reference; simulation does not rebase the original map.

Editor XR simulation restores the most recently used saved map before automatic hosting. It does not rely on native-anchor discovery to select a saved map. Real headset startup still uses the physical-space probe, and operator startup retains its own map-selection policy.

The size measurement tool retains the map ID, because map reads return detached snapshots. Reading another snapshot or changing size does not cancel measurement; replacing or unloading the map does.
