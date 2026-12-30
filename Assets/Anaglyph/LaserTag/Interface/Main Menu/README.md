# Main menu structure

The 1440 × 800 XR document in `Menu.prefab` centers a 720 × 480 player menu.
Every centered page uses the same 784 × 576 input area. It extends 32 px on
each side for the back chevron and 96 px below for the Match actions.
The gate and session share the same document, XR layer and input area.
The gate shows permissions, the limited-support warning or the password prompt.
The session keeps its navigation history while the gate is visible.

The menu's `session-nav` opens on the logo, Host, Join and Settings. Host starts the chosen connection
directly. Unavailable modes show the reason and open an explanation on press.
Home and Join both listen for nearby hosts. Join shows the discovery status and a throbber.
Connect manually pauses discovery while the address and room code fields are open.
Back returns to Join. Scan code opens the operator scanner.

Disconnecting manually as a client pauses discovery for all hosts. Staying on Join for
two seconds releases the pause. Leaving Join early cancels the timer, so Connect manually
keeps the pause. Closing the menu or waking from a long sleep also releases it.
Network drops and sleep don't start this pause. Whenever listening starts, discovery
waits at least three seconds before joining a host automatically.

Match and Playing show the connection IP above the title, or the room code for relay sessions.
Both pages use `SessionActions.uxml` for Settings and the session exit. Hosts see Stop hosting
and clients see Disconnect. Settings opens on the outer session stack so Back restores the
current match page.

In XR, Back targets the document under the controller ray. Away from UI,
Back navigates the visible side of the centered menu and closes it at the
root. While editing a map, off-panel Back stays assigned to object deletion.

Connections taking longer than 200 ms show a cancellable progress modal below any alerts.
Cancelling or failing returns to the originating page. A successful connection makes Match
the root of the session before the modal closes. On the Playing page, Resume closes the
menu and End match returns everyone to setup. The always-open companion
screen omits Resume. Closing the menu keeps the session.

Home, Join, Match and alerts use the same left-aligned `action-list`. Its labels are
64 px in XR and scale down on phones. The chevron and label turn red together on hover.
Prose uses Audiowide Regular and console logs use JetBrains Mono Regular, both at 18px.

In XR, the page expands from the pressed action as its label becomes the
background heading. The heading scales down to fit twice the page's content
width, excluding the gutters. Only the back chevron takes input. The shared
`back-page` style reserves equal gutters around the content in XR.
Touch screens use a separate header row. The heading moves
back as it grows and comes forward on Back. The menu controller's `Title Depth
In Meters` sets the final gap. At zero and on phones the title stays inline.

The XR controls and hand HUD use transparent compositor overlays above the scene.
Each visible heading keeps its layout anchor in the menu and draws in a
noninteractive world-space document sized to its text. During navigation the
outgoing title fades with its page while the other title moves independently.
The headings share panel settings and use no extra XR layers or cameras.
The world-space menu and its headings use `MenuOverlay` to draw over scene
geometry in the transparent pass. The controls sort above the headings even
without an XR compositor. Screen-space menus use the default UI material.

Settings shows a sidebar alongside each `settings-section`. Deeper pages
use the full width. Console opens on the session navigation stack with its own
heading. Back restores the section and sidebar. Demo is available in development
builds and the Editor. Phone back buttons pair a title with the chevron, and
categories open from a list.

Behind the centered XR menu, the front document stops drawing
and taking input. Secrets appears on the back when access is granted. Switching
sides preserves the current page.

`MainMenuController` fades the camera feed and virtual scene together. The two
tints are independent. `PassthroughStylingFeature` colors the camera feed by
luminance. `MenuSceneTint` multiplies the virtual scene's RGB in one draw before
the menu headings and controls. It leaves alpha intact so the headset, phone
or XR simulator can composite the feed underneath. The off-hand and phone
palettes restore the gameplay colors for placement.

Walking behind the XR menu reveals Secrets. The gate, hand palette and
touchscreens hide Secrets. Phones use the same pages, stacking choices in
portrait and keeping camera and menu actions at the physical edge of the device.

## Ownership

| Owner | Responsibility |
| --- | --- |
| `MainMenuController` | Session navigation, placement, visibility, room contrast and the flight to the hand. |
| `GateMenu` | Permission checks, password access and limited-support acknowledgement. |
| `SessionDiscoveryController` | Discovery activity and automatic pinned-host connection/retry policy. |
| `ConnectionMenu` | Connection forms, discovery/session/alignment progress, and connectivity warnings. |
| `ConnectionConnectivityMonitor` | Connectivity polling, Bluetooth state, and Android settings launch. It reports state; the menu chooses presentation. |
| `GameMenu` | Match/editing navigation, user actions, and composition of shared game binders. |
| `SettingsMenu` | Graphics, diagnostics, console visibility, and operator provisioning controls. |
| `MenuAlerts` | An area-specific error queue that survives hiding and rebinding. |

## Pages and styles

`MainMenu.uxml` hosts `ConnectionMenu`, which contains `GameMenu` and
`SettingsMenu` on separate pages. Edit the player grid in
[PlayerMatchSettingsPage.uxml](Game/PlayerMatchSettingsPage.uxml). Its columns stack
on narrow touchscreens. `PlayerMatchGrid` binds the controls to the same match
settings the operator uses. Time and score share a slot. Start opens Map when
required objects are missing.

In XR, the hovering controller's horizontal scroll steps a detent from its selected
value. Holding the stick repeats after 350 ms, then every 100 ms. Hover highlights
the pointed-at mark. The label always shows the selected value.

The XR menu samples its visibility curve from start to finish on both open and close.
Changing direction starts from the current position.

The XR document hops toward the off hand and shrinks mostly on the descent.
It returns in a straight line without the hop sound. The scan overlay follows
the centered palette's opacity as it crossfades with the match page.
The flight and return use separate durations. On phones the tools dock below the reticle.
The XR texture keeps its full resolution while its touch area follows the palette.
The hand carrying the palette suspends its ray and poke pointers until the palette
leaves the hand. With one controller, setup stays in the menu.

The headset's `maps-nav` still contains the loaded-space list, catalog and map editor.
There is no player-facing entry to this section. The operator reaches the same
`MapCatalogPage` from its Maps tab and uses `OperatorMapSettingsPage` for naming.

See [UI ownership](../README.md#where-to-edit-the-ui) for stylesheet locations and
[shared game forms](../Shared/Game/README.md) for the binding rules.

## Binding and visibility lifetimes

Navigation hides inactive pages. Closing the menu through `UIToolkitPanelXRSetup`
keeps the document and controller enabled. Input can stop before the closing animation ends.

Controllers bind the current tree on enable and release callbacks on disable.
`UIQuery.Require<T>` finds named controls. `UIEventBindings` tracks button and value
callbacks for disposal. The probe binder cancels outstanding work on disposal.
Alert queues survive rebinding and release their subscriptions on destruction.

Each `NavView` owns its direct child pages and modal priorities. The player theme sets
`--nav-modal-transition: slide-fade`. Modals rise from below as they fade in and
drop away as they fade out. The underlying page fades in place, and both pages
can draw beyond the view. Dismissing an alert returns to the page underneath.

## Verification

`MenuPresentationTests` covers localization, errors and return navigation.
`MenuBindingLifetimeTests` covers disposal and rebinding on a surviving tree.
`MapMenuCompositionTests` covers the shared catalog and platform controls.
`GameMenuTests`, `MainMenuControllerTests` and `TouchThemeTests` cover the menu layout,
session history and touch visibility. Physical tracking and permission prompts still
need device checks.

## Alignment references and simulator startup

Switching prerequisites are based on the map's reference state, not its preferred method's name. A map with no tags or saved anchors can establish its first reference, even when it contains objects. When references already exist, adding a reference for another method requires alignment to the existing frame. The setup action explains this requirement before enabling registration. A device that cannot recover the references must use a capable headset to add the new reference; simulation does not rebase the original map.

Editor XR simulation restores the most recently used saved map before automatic hosting. It does not rely on native-anchor discovery to select a saved map. Real headset startup still uses the physical-space probe, and operator startup retains its own map-selection policy.

The size measurement tool retains the map ID, because map reads return detached snapshots. Reading another snapshot or changing size does not cancel measurement; replacing or unloading the map does.
