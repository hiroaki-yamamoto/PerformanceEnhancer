---
id: req
title: Requirements Definition Document
---

# Overview
The purpose of this project is to create a performance mod (hereafter, the MOD)
for RimWorld.

# Required Resources
- A MOD runtime to improve performance
- Def files accompanying the runtime
- A thumbnail texture describing the MOD

# Referencing Other Mods

- Reference Overclock (Workshop ID: 3828406061) to gain insights into
  performance improvements.
  - However, **do not reuse Overclock's code; implement the code using a
    different approach.**
- You may also reference Missile Girl (Workshop ID: 3712928623) to gain further
  insights into performance improvements.
  - However, as with Overclock, **do not reuse Missile Girl's code; implement
    the code using a different approach.**

# Game Reverse Engineering

- Perform reverse engineering of the game and estimate computational complexity
  to gain insights into performance improvements.

# Non-Functional Requirements

- If any UI needs to be presented when creating this MOD, its design must
  respect the game's native UI design.

# Functional Requirements
- All optimizations in this MOD must be able to be enabled or disabled from the
  Mod Settings.
- If a better implementation than Missile Girl (Workshop ID: 3712928623) is
  possible, implement it and deprecate the use of Missile Girl.
  - If a more performance-efficient implementation than Missile Girl cannot be
    made and the player already has Missile Girl installed, make this MOD work
    cooperatively with Missile Girl to achieve higher performance.
