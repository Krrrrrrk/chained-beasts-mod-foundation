# Chained Beasts 1.2.0 compatibility

Foundation and Terms & Contusions **1.1.6** target **Chained Beasts 1.2.0 / Steam build 27542405**, Windows x64, Unity 6000.3.21f1 and BepInEx 6 IL2CPP x64 build 791.

**1.1.6 checkpoint fix:** 1.2.0 writes sparse `skills` and `injuries` dictionaries with `{level, order}` values instead of the old arrays. The original 1.1.5 parser threw during `CreateCheckpoint`; the native caller then received no run checkpoint and failed its serializer. This can interrupt the lobby/run transition. The fix reads the named `None` discriminator, retains exact disk identities, and normalizes only the native count-controlled arrays for restore comparison. New fields such as tattoos and meta progression remain part of the checkpoint identity.

The 21 current-schema regression checks reproduce the original exception before the fix and pass after it. The existing 95 transfer and 39 protocol checks also pass. These are offline checks. The maintainer subsequently confirmed the current setup was fixed and working in a surface-level retest on 2026-12-31, including the reported movement issue. Run the focused checks with `dotnet run --project checks/CheckpointSchemaChecks/CheckpointSchemaChecks.csproj -c Release`.

Use the matching Foundation + TC ZIP from the [1.1.6 release](https://github.com/Krrrrrrk/chained-beasts-mod-foundation/releases/tag/v1.1.6). Standalone FPS is optional; use **0.2.3** if installed. Divine Numbers **0.2.7** is independent. All other companion mods are archived and are outside this update.

This release refreshes the build guard, run-start and checkpoint signatures, skill/affliction catalog arguments, damage-event and projectile signatures, throwing coroutine bindings and native camera entries. It leaves the newly folded empty flamethrower AttackEffect wrapper unpatched. Existing custom content IDs, local-resume fixes and failed-restore guards are retained.

Close the game, back up saves/config/plugins together, then replace old copies with the matching new DLLs. Keep only one copy of each plugin. BepInEx may regenerate game bindings on the next normal launch. Releases targeting earlier game versions are not fallback DLLs for 1.2.0.

Compilation, native metadata inspection and offline checks pass. The maintainer reports basic play working on the current setup: Foundation/TC 1.1.6, FPS 0.2.3 and Divine Numbers 0.2.7. Broader mechanics, individual camera modes, multiplayer and save/restore edge cases remain unverified. The agent did not launch the game; the current playtest report came from the maintainer.
