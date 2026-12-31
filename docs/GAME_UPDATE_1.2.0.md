# Chained Beasts 1.2.0 compatibility

Foundation and Terms & Contusions **1.1.5** target **Chained Beasts 1.2.0 / Steam build 27542405**, Windows x64, Unity 6000.3.21f1 and BepInEx 6 IL2CPP x64 build 791.

Use the matching Foundation + TC ZIP from the [1.1.5 release](https://github.com/Krrrrrrk/chained-beasts-mod-foundation/releases/tag/v1.1.5). Standalone FPS is optional; use **0.2.3** if installed. Divine Numbers **0.2.7** is independent. All other companion mods are archived and are outside this update.

This release refreshes the build guard, run-start and checkpoint signatures, skill/affliction catalog arguments, damage-event and projectile signatures, throwing coroutine bindings and native camera entries. It leaves the newly folded empty flamethrower AttackEffect wrapper unpatched. Existing custom content IDs, local-resume fixes and failed-restore guards are retained.

Close the game, back up saves/config/plugins together, then replace old copies with the matching new DLLs. Keep only one copy of each plugin. BepInEx may regenerate game bindings on the next normal launch. Releases targeting earlier game versions are not fallback DLLs for 1.2.0.

Compilation, native metadata inspection and offline checks pass. No game was launched for this update. Gameplay, multiplayer, camera handoff and save/restore retesting remain pending. Earlier manual test reports apply to the builds on which they were made.
