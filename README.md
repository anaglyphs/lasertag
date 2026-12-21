# Lasertag

Lasertag is a mixed reality colocated multiplayer FPS for Meta Quest 3 and other XR devices. It's an experimental multiplayer game for people in the same physical space.

# [Join the beta ➔](https://www.meta.com/s/59aIPXxXi)

### [Website & video ➔](https://anagly.ph/)

### [Join the discord ➔](https://discord.com/invite/DgTqG5A6BD)

## AI Disclosure

I've used AI extensively in this project since early June 2026. I hate that AI is replacing humans in knowledge and creative work, but I have a tech job where I sit in front of a computer all day, and I don't want to do much more of that in my free time. That's my poor & selfish excuse, and I'd rather this game exist via AI than not exist at all. This is a big reason why the project is open source.

## Code

Lasertag uses Unity and the Netcode for GameObjects multiplayer package. My NGO configuration is unusual: Lasertag uses NGO's Distributed Authority mode but via LAN ('DAHost' mode) instead of through Unity's cloud services (CMB Services). While undocumented, everything but host migration works.

Lasertag features a custom live environment scanning system that progressively scans and meshes the environment during play. The environment scan is used for physics collision and visual occlusion.

The game also features a SLAM/VPS system using XFeat. It suplemenents XR devices' built in tracking to maintain decent alignment in large spaces. It also allows cross-platform device alignment (aka 'shared anchors') via LightGlue.

## License

Lasertag is released under the MIT License. Please steal my code!

## Credits

- UI sounds from [Fourier](https://opengameart.org/users/fourier) on [opengameart.org](opengameart.org)
- "Level up sound effects" by [Bart Kelsey](https://opengameart.org/users/bart). Commissioned by Will Corwin for [OpenGameArt.org](http://opengameart.org)
- [Meshia Mesh Simplification](https://github.com/RamType0/Meshia.MeshSimplification) — called by the environment scanner system for mesh simplification. Excellent package!
