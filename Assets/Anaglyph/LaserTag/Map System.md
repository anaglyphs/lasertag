## Spaces and maps

A **space** is one physical room and its maps, saved together as one JSON document under
`Application.persistentDataPath/spaces-v3`. A **map** is one layout of that room. Poses are in
the space's frame; the frame only changes when alignment is reset, and the maps keep their poses through that. The previous `map-catalog-v2`
catalog is imported once on first launch and left in place. See
[Spaces and maps: implementation](../../../readme/map-spaces.md).

Headsets probe saved spaces on startup against each space's visual map. A matching
space loads automatically, the most recently used one when several match. A healthy probe with
no matches reuses a blank space or makes one with a starter map. The operator loads its most
recent space and can create spaces. Editor simulation restores the last space.

Changing maps within a space keeps alignment and the live environment scan. Leaving the space
clears the scan.

Alignment is visual: a headset relocalizes against the space's saved visual map, and joiners
align to the host's. Spaces saved by older versions still load; their tags and anchors are ignored.

In a session the host's space is the session's. Clients see it and never save it. A PC operator
hosts without a rig.
