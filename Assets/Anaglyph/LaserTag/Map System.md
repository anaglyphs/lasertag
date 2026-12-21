## Spaces and maps

A **space** is one physical room and its maps, saved together as one JSON document under
`Application.persistentDataPath/spaces-v3`. A **map** is one layout of that room. Poses are in
the space's frame, which can be recovered across sessions.

Headsets rank saved spaces by visual similarity on startup. Known Wi-Fi access points,
names and placed objects help choose which candidate to try. The headset then checks its
pose against that space's visual map. A completed search with no match starts a blank space.
An operator can host without a rig and load or create spaces. Editor simulation restores
the last space.

Changing maps within a space keeps alignment and the live environment scan. Leaving the space
clears the scan.

A returning headset relocalizes against the space's saved visual map. Joiners can align
using the session's visual map or a supported runtime's shared anchor.

The host supplies the session space. A localized client can keep a copy when the space has
placed objects. This can replace the client's previous local space and its saved files, even
while visual confirmation is pending.
