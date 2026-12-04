## About
Lasertag is a mixed reality colocated multiplayer FPS for Meta Quest 3 and other XR devices. It's an experimental multiplayer game for people in the same physical space.

Lasertag uses Unity and the Netcode for GameObjects multiplayer package. My NGO configuration is unusual: Lasertag uses NGO's Distributed Authority mode but via LAN ('DAHost' mode) instead of through Unity's cloud services (CMB Services). While undocumented, everything but host migration works.

Lasertag features a custom live environment scanning system that progressively scans and meshes the environment during play. The environment scan is used for physics collision and visual occlusion.

The game also features a SLAM/VPS system using XFeat. It suplemenents XR devices' built in tracking to maintain decent alignment in large spaces. It also allows cross-platform device alignment (aka 'shared anchors') via LightGlue. 

## MCP
This project should have Unity's official MCP server enabled. Its `mcp__unity_mcp__Unity_*` tools may be dynamically exposed rather than shown in the initial tool list. Before claiming the MCP server is unavailable, discover or inspect the available tools for that prefix and make a harmless read-only call such as `Unity_ReadConsole`. Warn the user only if those tools are unavailable or the verification call fails.

Two Unity MCP servers are configured in `.mcp.json`: `unity-mcp` is pinned to the main editor and `unity-mcp-player2` to Multiplayer Play Mode Player 2 (`Library/VP/mppm48239993`). Player 2 tools only respond while that player is 
