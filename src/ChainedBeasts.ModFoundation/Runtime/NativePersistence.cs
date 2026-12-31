extern alias GameJson;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using ChainedBeasts.ModFoundation.Content;
using ChainedBeasts.ModFoundation.State;
using ChainedBeasts.ModFoundation.Networking;
using UnityEngine;
using NativeTask = Il2CppSystem.Threading.Tasks.Task;
using NativeJson = GameJson::Newtonsoft.Json.JsonConvert;

namespace ChainedBeasts.ModFoundation.Runtime;

/// <summary>The only game adapter for external checkpoint ownership and feature state.</summary>
internal static class NativePersistence
{
    private static CheckpointStore _store;
    private static string _savePath;
    private static int _noneIndex;
    private static int _awardCount;
    private static readonly CheckpointWireBinding WireBinding = new();
    private static string _previewWarning;
    private static readonly RunStateSession State = new();
    private static readonly Dictionary<string, CheckpointEnvelope> Captured = new(StringComparer.Ordinal);
    private static readonly List<WriteTicket> Writes = new();
    private static readonly HashSet<string> CaptureFailures = new(StringComparer.Ordinal);
    private static CheckpointEnvelope _restoring;
    private static bool _restoreFailed;
    internal static bool IsRestoring => _restoring is not null;
    internal static string Mode => GameManager.InstanceExists ? GameManager.Instance.CurrentGameMode.ToString() : "Solo";
    internal static string RunKey => State.RunKey;
    internal static string BattleKey => State.BattleKey;

    private sealed class WriteTicket
    {
        internal NativeTask Task;
        internal List<CheckpointIdentity> Identities = new();
    }
    internal sealed class MarkerScope
    {
        internal List<(PlayerData.Checkpoint Checkpoint, ContentCategory Category, int Index, int Level, int Order)> Values = new();
    }
    internal sealed class PlayerRestoreScope
    {
        internal MarkerScope Markers;
        internal PlayerContentState State;
    }

    internal static void Install(Harmony harmony, ManualLogSource logger)
    {
        _noneIndex = NativeIndex(ContentCategory.Skill, (int)SkillType.None);
        _awardCount = Enum.GetValues(typeof(AwardType)).Length;
        _store = new CheckpointStore(Path.Combine(Application.persistentDataPath, "ModFoundation", "checkpoints"));
        _savePath = Path.Combine(Application.persistentDataPath, "SaveData");
        void Patch(Type type, string name, string prefix = null, string postfix = null, string finalizer = null, params Type[] parameters) =>
            FeaturePatcher.Patch(harmony, typeof(NativePersistence), FeaturePatcher.RequireMethod(type, name, parameters), prefix, postfix, finalizer);
        Patch(typeof(RunDataManager), nameof(RunDataManager.CreateCheckpoint), postfix: nameof(Capture));
        Patch(typeof(PlayerData.Checkpoint), nameof(PlayerData.Checkpoint.Validate), prefix: nameof(ValidateBefore), finalizer: nameof(ValidateFinally));
        Patch(typeof(NetworkSession), nameof(NetworkSession.RestoreCheckpoint), prefix: nameof(AllowRestore));
        Patch(typeof(NetworkSession), nameof(NetworkSession.ExecuteRestoreStepRpc), prefix: nameof(ContinueRestore), parameters: new[] { typeof(int) });
        Patch(typeof(RunDataManager), nameof(RunDataManager.RestoreCheckpoint), nameof(RestoreBefore), nameof(RestoreAfter), nameof(RestoreFinally), typeof(RunDataManager.Checkpoint), typeof(bool));
        Patch(typeof(PlayerData), nameof(PlayerData.RestoreCheckpoint), nameof(PlayerRestoreBefore), nameof(PlayerRestoreAfter), nameof(PlayerRestoreFinally), typeof(PlayerData.Checkpoint));
        Patch(typeof(PlayerData), nameof(PlayerData.OnCheckpointSynced), nameof(SyncBefore), null, nameof(ValidateFinally), typeof(PlayerData.Checkpoint), typeof(bool));
        Patch(typeof(NetworkSession), nameof(NetworkSession.ClearCheckpoint), postfix: nameof(Cleared));
        Patch(typeof(RunDataManager), nameof(RunDataManager.Reset), prefix: nameof(Reset));
        Patch(typeof(RunDataManager), nameof(RunDataManager.StartNewRunRpc), postfix: nameof(NewRun), parameters: new[]
            { typeof(int), typeof(int), typeof(AscensionLevel), typeof(DifficultyConfig), typeof(Il2CppStructArray<MetaUnlock>), typeof(Il2CppStructArray<InjuryType>), typeof(int), typeof(int), typeof(int) });
        Patch(typeof(GameLevel), "OnStateChanged", postfix: nameof(LevelStateChanged), parameters: new[] { typeof(int) });
        foreach (var platform in new[] { typeof(Platforms.Steam), typeof(Platforms.Standalone) })
            Patch(platform, nameof(Platforms.Steam.WriteFile), nameof(WriteBefore), nameof(WriteAfter), null,
                typeof(string), typeof(Il2CppStructArray<byte>), typeof(IPlatform.Sku));
        logger.LogInfo("[Foundation] checkpoint bridge installed; sidecars publish only after successful native platform writes");
    }

    private static string SnapshotKey(CheckpointIdentity identity) => identity.RunKey + ":" + identity.Token + ":" + identity.NativeFingerprint;
    private static string Serialize(RunDataManager.Checkpoint checkpoint) => NativeJson.SerializeObject(checkpoint);
    private static CheckpointIdentity Identity(RunDataManager.Checkpoint checkpoint) => CheckpointJson.Identify(Serialize(checkpoint), Mode, _noneIndex);
    private static CheckpointIdentity CurrentRun(RunDataManager manager) => new(Mode, manager.RunSeed, manager.runStartTime,
        0, new string('0', 64), PlayerIds(manager));

    private static int[] PlayerIds(RunDataManager manager)
    {
        var result = new int[manager.playerDatas?.Count ?? 0];
        for (var index = 0; index < result.Length; index++) result[index] = manager.playerDatas[index].playerID;
        return result;
    }
    internal static PlayerData PlayerById(RunDataManager manager, int id) => FindPlayer(manager, id);
    private static PlayerData FindPlayer(RunDataManager manager, int id)
    {
        for (var index = 0; index < manager.playerDatas.Count; index++)
            if (manager.playerDatas[index].playerID == id) return manager.playerDatas[index];
        throw new InvalidOperationException("Checkpoint player does not match the live solo roster.");
    }

    private static void EnsureRun(RunDataManager manager)
    {
        var run = CurrentRun(manager);
        if (!State.Start(run.RunKey)) return;
        Captured.Clear();
        WireBinding.RetainRun(run.RunKey);
        NativeOwnership.Reset();
        FoundationServices.PublishReset();
    }

    internal static PlayerContentState PlayerState(PlayerData player)
    {
        if (!SessionAccess.GameplayReady || player is null)
            throw new InvalidOperationException("Persistent feature state requires an active compatible game session.");
        var manager = NetworkSession.Instance.runDataManager;
        if (FindPlayer(manager, player.playerID).Pointer != player.Pointer)
            throw new InvalidOperationException("Preview/stale PlayerData cannot mutate live persistent feature state.");
        EnsureRun(manager);
        if (!State.Players.TryGetValue(player.playerID, out var state)) State.Players.Add(player.playerID, state = new());
        return state;
    }

    private static void Capture(RunDataManager __instance, RunDataManager.Checkpoint __result)
    {
        if (_restoreFailed) throw new InvalidDataException("Checkpoint capture refused after a failed restore; return to the main menu.");
        if (!__instance.IsServer || __result?.playerDatas is null || __result.playerCount < 1 || (!SessionAccess.IsSoloMode && !NativeMultiplayer.Ready)) return;
        EnsureRun(__instance);
        try { NativeCombat.RequireSettledCheckpoint(); FoundationServices.CaptureFeatures(__instance); NetworkCheckpoints.RequireOwners(__instance); }
        catch { CaptureFailures.Add(CurrentRun(__instance).RunKey); throw; }
        if (!FoundationServices.Content.Entries.Any(value => value.Storage == OwnershipStorage.ExternalCheckpoint) &&
            !State.Players.Values.Any(value => value.Ownership.Count > 0 || value.Features.Count > 0)) return;
        var first = __result.playerDatas[0];
        if (first.skillLevels[_noneIndex] != 0 || first.skillOrder[_noneIndex] != 0)
            throw new InvalidOperationException("Foundation checkpoint discriminator conflicts with occupied native None storage.");
        var run = CurrentRun(__instance);
        var used = new HashSet<int>(Captured.Values.Where(value => value.Identity.RunKey == run.RunKey).Select(value => value.Identity.Token));
        var token = _store.AllocateToken(run, used);
        first.skillLevels[_noneIndex] = CheckpointEnvelope.Marker;
        first.skillOrder[_noneIndex] = token;
        var identity = Identity(__result);
        var envelope = new CheckpointEnvelope { Identity = identity, LegacyImported = State.LegacyImported };
        for (var index = 0; index < __result.playerCount; index++)
        {
            var checkpointPlayer = __result.playerDatas[index];
            var player = FindPlayer(__instance, checkpointPlayer.playerID);
            var state = State.Players.TryGetValue(player.playerID, out var prior) ? Clone(prior) : new PlayerContentState();
            foreach (var definition in FoundationServices.Content.Entries.Where(value => value.Enabled))
            {
                state.Ownership.Remove(definition.Key);
                var level = Owned(player, definition);
                if (level <= 0) continue;
                var order = definition.Category switch
                {
                    ContentCategory.Skill => player.skillOrder.ContainsKey((SkillType)definition.NumericId) ? player.skillOrder[(SkillType)definition.NumericId] : 0,
                    ContentCategory.Affliction => player.injuryOrder.ContainsKey((InjuryType)definition.NumericId) ? player.injuryOrder[(InjuryType)definition.NumericId] : 0,
                    _ => 0
                };
                state.Ownership.Add(definition.Key, new OwnedContentState(definition.Category, definition.NumericId, level, order));
            }
            state.SetFeature("foundation:battle-key", State.BattleKey);
            if (NativeMultiplayer.Online) state.SetFeature("foundation:ledger-paid", MultiplayerServices.LedgerPaid(player.playerID));
            if (NativeMultiplayer.Online) state.SetFeature("foundation:gold-guard", NativeMultiplayer.CaptureGoldGuard(player.playerID));
            envelope.Players.Add(checkpointPlayer.playerID, state);
        }
        Captured.Add(SnapshotKey(identity), envelope.Clone());
        if (NativeMultiplayer.Online) NetworkCheckpoints.Publish(envelope, CheckpointWireProjection.Fingerprint(Serialize(__result), _awardCount));
        CaptureFailures.Remove(identity.RunKey);
    }

    private static PlayerContentState Clone(PlayerContentState value) =>
        System.Text.Json.JsonSerializer.Deserialize<PlayerContentState>(System.Text.Json.JsonSerializer.Serialize(value));
    private static int Owned(PlayerData player, ContentDescriptor definition) => definition.Category switch
    {
        ContentCategory.Skill => player.HasSkill((SkillType)definition.NumericId),
        ContentCategory.Affliction => player.HasInjuryInData((InjuryType)definition.NumericId),
        ContentCategory.Equipment => player.HasEquipment((PurchaseType)definition.NumericId) || player.previousEquipment == (PurchaseType)definition.NumericId ? 1 : 0,
        ContentCategory.Surgery => player.previousSurgeries.Contains((SurgeryType)definition.NumericId) ? 1 : 0,
        _ => 0
    };

    private static bool WriteBefore(string fileName, Il2CppStructArray<byte> data, IPlatform.Sku sku, ref NativeTask __result, out WriteTicket __state)
    {
        __state = null;
        if (fileName != "SaveData" || sku != IPlatform.Sku.DEFAULT || data is null) return true;
        try
        {
            if (_restoreFailed) throw new InvalidDataException("SaveData write refused after a failed restore; return to the main menu.");
            var payload = Encoding.UTF8.GetString(data.ToArray());
            var ticket = new WriteTicket();
            foreach (var identity in CheckpointJson.FromSave(payload, _noneIndex))
            {
                if (CaptureFailures.Contains(identity.RunKey)) throw new InvalidDataException("Feature state capture failed for this native run checkpoint.");
                if (Captured.TryGetValue(SnapshotKey(identity), out var snapshot)) _store.Prepare(snapshot);
                if (_store.HasPrepared(identity)) ticket.Identities.Add(identity);
                else if (identity.Token > 0)
                    throw new InvalidDataException("Marked native checkpoint has no matching prepared custom snapshot.");
            }
            __state = ticket;
            return true;
        }
        catch (Exception exception)
        {
            FoundationServices.Logger?.LogError("[Foundation] SaveData write BLOCKED because its matching custom snapshot could not be prepared; previous native file preserved: " + exception);
            __result = NativeTask.FromException(new Il2CppSystem.InvalidOperationException("Custom checkpoint preparation failed; previous save preserved."));
            return false;
        }
    }
    private static void WriteAfter(NativeTask __result, WriteTicket __state)
    {
        if (__state is null || __result is null || __state.Identities.Count == 0) return;
        if (Writes.Any(value => value.Task.Pointer == __result.Pointer)) return;
        __state.Task = __result;
        Writes.Add(__state);
        Tick();
    }
    internal static void Tick()
    {
        foreach (var ticket in Writes.ToArray())
        {
            try
            {
                if (!ticket.Task.IsCompleted) continue;
                Writes.Remove(ticket);
                var succeeded = !ticket.Task.IsFaulted && !ticket.Task.IsCanceled;
                foreach (var identity in ticket.Identities) _store.Commit(identity, succeeded);
                if (!succeeded) FoundationServices.Logger?.LogError("[Foundation] native SaveData task failed; custom snapshots remain uncommitted");
                else FoundationServices.Logger?.LogInfo("[Foundation] matching custom checkpoint snapshots committed after native SaveData success");
            }
            catch (Exception exception)
            {
                Writes.Remove(ticket);
                FoundationServices.Logger?.LogError("[Foundation] custom checkpoint commit failed; pending snapshot preserved: " + exception);
            }
        }
    }

    private static CheckpointEnvelope Load(RunDataManager.Checkpoint checkpoint)
    {
        var identity = Identity(checkpoint);
        if (Captured.TryGetValue(SnapshotKey(identity), out var captured)) return captured.Clone();
        if (identity.Token == 0)
        {
            if (_store.HasPrepared(identity))
            {
                var provenLegacy = File.Exists(_savePath) && CheckpointJson.FromSave(File.ReadAllText(_savePath), _noneIndex)
                    .Any(value => value.NativeFingerprint == identity.NativeFingerprint && value.RunKey == identity.RunKey);
                return _store.Read(identity, provenLegacy);
            }
            // Legacy checkpoints contain no external feature state. Import only
            // explicitly registered legacy markers; never call an acquisition API.
            var legacy = new CheckpointEnvelope { Identity = identity, LegacyImported = true };
            for (var playerIndex = 0; playerIndex < checkpoint.playerCount; playerIndex++)
            {
                var native = checkpoint.playerDatas[playerIndex];
                var state = new PlayerContentState();
                foreach (var reserved in new[] { (ContentCategory.Skill, (int)SkillType.None),
                    (ContentCategory.Affliction, (int)InjuryType.EmptySlot1) })
                {
                    var levels = reserved.Item1 == ContentCategory.Skill ? native.skillLevels : native.injuryLevels;
                    if (levels[NativeIndex(reserved.Item1, reserved.Item2)] != 0 &&
                        !FoundationServices.Content.Entries.Any(value => value.Legacy?.ArrayCategory == reserved.Item1 &&
                            value.Legacy.NativeMarkerId == reserved.Item2))
                        throw new InvalidDataException("Legacy Foundation marker has no migration owner. Load the compatible original content pack for its first import.");
                }
                foreach (var definition in FoundationServices.Content.Entries.Where(value => value.Legacy is not null))
                {
                    var markerIndex = NativeIndex(definition.Legacy.ArrayCategory, definition.Legacy.NativeMarkerId);
                    var levels = definition.Legacy.ArrayCategory == ContentCategory.Skill ? native.skillLevels : native.injuryLevels;
                    var orders = definition.Legacy.ArrayCategory == ContentCategory.Skill ? native.skillOrder : native.injuryOrder;
                    var level = levels[markerIndex];
                    if (level < 0 || level > definition.MaximumLevel) throw new InvalidDataException("Legacy marker conflicts with its registered meaning.");
                    StateProjection.ImportLegacy(state, definition.Key, definition, level, orders[markerIndex]);
                }
                legacy.Players.Add(native.playerID, state);
            }
            // A legacy import can itself be saved only when the exact native
            // checkpoint is successfully written, using the same prepare/commit path.
            Captured.TryAdd(SnapshotKey(identity), legacy.Clone());
            return legacy;
        }
        var proof = File.Exists(_savePath) && CheckpointJson.FromSave(File.ReadAllText(_savePath), _noneIndex)
            .Any(value => value.Mode == identity.Mode && value.RunKey == identity.RunKey && value.Token == identity.Token && value.NativeFingerprint == identity.NativeFingerprint);
        return _store.Read(identity, proof);
    }

    private static bool AllowRestore(NetworkSession __instance)
    {
        if (!__instance.IsServer) return true;
        if (NativeMultiplayer.Online && !NativeMultiplayer.Ready) return false;
        try
        {
            var checkpoint = __instance.LastCheckpoint?.runData;
            if (checkpoint is not null)
            {
                var envelope = LoadForLiveRestore(checkpoint, allowPersisted: true);
                foreach (var state in envelope.Players.Values) StateProjection.RequireAvailableOwnership(state, FoundationServices.Content);
                FoundationServices.ValidateFeatures(envelope);
                if (NativeMultiplayer.Online && !NetworkCheckpoints.AllowRestore(__instance, envelope,
                    CheckpointWireProjection.Fingerprint(Serialize(checkpoint), _awardCount))) return false;
            }
            _restoreFailed = false;
            return true;
        }
        catch (Exception exception)
        {
            FoundationServices.Logger?.LogError("[Foundation] checkpoint restore BLOCKED before native restore: " + exception +
                " Restore the matching SaveData and ModFoundation/checkpoints backup together.");
            return false;
        }
    }
    private static bool ContinueRestore() => !_restoreFailed;
    private static void RestoreBefore(RunDataManager.Checkpoint checkpoint)
    {
        if (!SessionAccess.IsSoloMode && !NativeMultiplayer.Ready) return;
        _restoring = LoadForLiveRestore(checkpoint);
        FoundationServices.ValidateFeatures(_restoring);
        foreach (var state in _restoring.Players.Values) StateProjection.RequireAvailableOwnership(state, FoundationServices.Content);
        State.Restore(_restoring);
        FoundationServices.PublishReset(); // Clear transient charges; ownership restore is assignment, never acquisition.
    }
    private static void RestoreAfter()
    {
        if (_restoring is not null)
        {
            NativeMultiplayer.Ledger.Clear();
            NativeMultiplayer.LedgerBattle = State.BattleKey;
            foreach (var entry in _restoring.Players) if (entry.Value.GetFeature<bool>("foundation:ledger-paid")) NativeMultiplayer.Ledger.Add(entry.Key);
            NativeMultiplayer.RestoreGoldGuards(_restoring);
            FoundationServices.PublishRestore(_restoring.Identity.NativeFingerprint);
            NetworkCheckpoints.RestoreApplied();
        }
    }
    private static Exception RestoreFinally(Exception __exception)
    {
        _restoring = null;
        if (__exception is not null)
        {
            _restoreFailed = true;
            FoundationServices.Logger?.LogError("[Foundation] checkpoint apply failed; further restore steps and saving are blocked. Return to the main menu. " + __exception);
        }
        if (__exception is not null && NativeMultiplayer.Online) NetworkCheckpoints.RestoreFailed(__exception);
        return __exception;
    }

    private static CheckpointEnvelope LoadForLiveRestore(RunDataManager.Checkpoint checkpoint, bool allowPersisted = false)
    {
        // Disk identities stay exact. Online restores require the trusted host
        // transfer; local restores may prove normalization against the persisted save.
        if (NativeMultiplayer.Online && WireBinding.TryResolve(Serialize(checkpoint), Mode, _noneIndex,
            _awardCount, NetworkCheckpoints.Epoch, out var transferred)) return transferred;
        if (NativeMultiplayer.Online && !allowPersisted && Identity(checkpoint).Token > 0)
            throw new InvalidDataException("Native checkpoint has no matching current host transfer authorization.");
        try { return Load(checkpoint); }
        catch (Exception exception) when (!NativeMultiplayer.Online && Identity(checkpoint).Token > 0 && File.Exists(_savePath) &&
            (exception is InvalidDataException || exception is FileNotFoundException))
        {
            var saved = _store.ReadLocalRestore(Serialize(checkpoint), Mode, _noneIndex, _awardCount, File.ReadAllText(_savePath));
            FoundationServices.Logger?.LogInfo("[Foundation] local resume matched native RPC normalization to saved checkpoint: " +
                saved.Identity.RunKey + "/" + saved.Identity.Token);
            return saved;
        }
    }

    internal static void AuthorizeWireTransfer(CheckpointEnvelope envelope, string wireFingerprint, string epoch, string generation) =>
        WireBinding.Authorize(envelope, wireFingerprint, epoch, generation);
    internal static void ClearWireTransfer() => WireBinding.Clear();
    internal static void RetainWireRun(string runKey) => WireBinding.RetainRun(runKey);

    private static void PlayerRestoreBefore(PlayerData.Checkpoint checkpoint, out PlayerRestoreScope __state)
    {
        __state = new PlayerRestoreScope();
        if (SessionAccess.IsSoloMode || NativeMultiplayer.Ready)
        {
            var snapshot = _restoring;
            if (snapshot is null)
            {
                // The native character-preview path restores PlayerData directly.
                // Only use the saved root if this player checkpoint is an exact match.
                var root = (Mode == "Online" ? PersistentData.Current?.CheckpointOnline : Mode == "Local" ? PersistentData.Current?.CheckpointLocal : PersistentData.Current?.CheckpointSolo)?.runData;
                if (root?.playerDatas is not null)
                {
                    string PlayerFingerprint(PlayerData.Checkpoint value) => NativeMultiplayer.Online
                        ? CheckpointWireProjection.PlayerFingerprint(NativeJson.SerializeObject(value), _awardCount)
                        : CheckpointJson.Fingerprint(NativeJson.SerializeObject(value));
                    var wanted = PlayerFingerprint(checkpoint);
                    for (var index = 0; index < root.playerCount; index++)
                        if (PlayerFingerprint(root.playerDatas[index]) == wanted)
                        {
                            try { snapshot = LoadForLiveRestore(root, allowPersisted: true); }
                            catch (Exception exception) when (NativeMultiplayer.Online && (exception is InvalidDataException || exception is FileNotFoundException))
                            {
                                // Normal checkpoint sync and the trusted custom transfer can
                                // arrive in either order. This is only a character preview;
                                // never abort its native callback while awaiting the sidecar.
                                if (_previewWarning != wanted)
                                { _previewWarning = wanted; FoundationServices.Logger?.LogWarning("[Foundation] character preview awaits its matching host checkpoint transfer; native preview continues: " + exception.Message); }
                            }
                            break;
                        }
                }
            }
            if (snapshot is not null) snapshot.Players.TryGetValue(checkpoint.playerID, out __state.State);
        }
        __state.Markers = Hide(checkpoint);
    }
    private static void PlayerRestoreAfter(PlayerData __instance, PlayerRestoreScope __state)
    {
        if (__state?.State is not null) ApplyExternalOwnership(__instance, __state.State);
        else
            // Native RestoreCheckpoint clears these dictionaries and reconstructs
            // only enum members. An early preview can have no custom snapshot yet;
            // repair absent zero slots without overwriting known ownership.
            ExternalOwnershipProjection.EnsureDefaults(FoundationServices.Content,
                (category, id, field) => HasExternalSlot(__instance, category, id, field),
                (category, id, field, value) => SetExternalSlot(__instance, category, id, field, value));
    }
    private static void Set<T>(Il2CppSystem.Collections.Generic.Dictionary<T, int> values, T key, int value)
    { if (values.ContainsKey(key)) values[key] = value; else values.Add(key, value); }
    private static Exception PlayerRestoreFinally(Exception __exception, PlayerRestoreScope __state)
    {
        RestoreMarkers(__state?.Markers);
        if (__exception is not null && NativeMultiplayer.Online && IsRestoring) NetworkCheckpoints.RestoreFailed(__exception);
        return __exception;
    }
    private static void ValidateBefore(PlayerData.Checkpoint __instance, out MarkerScope __state) => __state = Hide(__instance);
    private static void SyncBefore(PlayerData.Checkpoint checkpoint, out MarkerScope __state) => __state = Hide(checkpoint);
    private static Exception ValidateFinally(Exception __exception, MarkerScope __state)
    { RestoreMarkers(__state); return __exception; }

    private static MarkerScope Hide(PlayerData.Checkpoint checkpoint)
    {
        var scope = new MarkerScope();
        if (checkpoint is null) return scope;
        void HideValue(ContentCategory category, int index)
        {
            if (scope.Values.Any(value => value.Category == category && value.Index == index)) return;
            var levels = category == ContentCategory.Skill ? checkpoint.skillLevels : checkpoint.injuryLevels;
            var orders = category == ContentCategory.Skill ? checkpoint.skillOrder : checkpoint.injuryOrder;
            if (levels is null || orders is null || index < 0 || index >= levels.Length || index >= orders.Length || levels[index] == 0) return;
            scope.Values.Add((checkpoint, category, index, levels[index], orders[index]));
            levels[index] = 0; orders[index] = 0;
        }
        if (checkpoint.skillLevels is not null && _noneIndex < checkpoint.skillLevels.Length && checkpoint.skillLevels[_noneIndex] == CheckpointEnvelope.Marker)
            HideValue(ContentCategory.Skill, _noneIndex);
        foreach (var definition in FoundationServices.Content.Entries.Where(value => value.Legacy is not null))
            HideValue(definition.Legacy.ArrayCategory, NativeIndex(definition.Legacy.ArrayCategory, definition.Legacy.NativeMarkerId));
        return scope;
    }
    private static void RestoreMarkers(MarkerScope scope)
    {
        if (scope is null) return;
        foreach (var value in scope.Values)
        {
            var levels = value.Category == ContentCategory.Skill ? value.Checkpoint.skillLevels : value.Checkpoint.injuryLevels;
            var orders = value.Category == ContentCategory.Skill ? value.Checkpoint.skillOrder : value.Checkpoint.injuryOrder;
            if (levels is not null && orders is not null && value.Index < levels.Length && value.Index < orders.Length)
            { levels[value.Index] = value.Level; orders[value.Index] = value.Order; }
        }
        scope.Values.Clear();
    }
    private static int NativeIndex(ContentCategory category, int nativeId)
    {
        var type = category == ContentCategory.Skill ? typeof(SkillType) : typeof(InjuryType);
        var index = 0;
        foreach (var value in Enum.GetValues(type)) { if (Convert.ToInt32(value) == nativeId) return index; index++; }
        throw new InvalidOperationException("Native marker enum value is absent.");
    }

    private static void Reset()
    {
        _restoreFailed = false;
        if (!IsRestoring) NetworkCheckpoints.ResetRun(null);
        State.Clear();
        Captured.Clear();
        CaptureFailures.Clear();
        NativeOwnership.Reset();
        FoundationServices.PublishReset();
        // Committed/pending snapshots are immutable archives for older save
        // rollback. They are never selected as current state by a run seed alone.
    }
    private static void Cleared(NetworkSession __instance)
    {
        if (__instance.IsServer && __instance.LastCheckpoint is null) Reset();
    }
    private static void NewRun(RunDataManager __instance)
    {
        if ((SessionAccess.IsSoloMode || NativeMultiplayer.Ready) && __instance.runStartTime != 0)
        { NetworkCheckpoints.ResetRun(CurrentRun(__instance).RunKey); EnsureRun(__instance); }
    }
    private static void LevelStateChanged(GameLevel __instance, int stateIdx)
    {
        if (stateIdx != (int)GameLevel.eSceneState.RUNNING || !SessionAccess.GameplayReady || !NetworkSession.InstanceExists) return;
        var manager = NetworkSession.Instance.runDataManager;
        EnsureRun(manager);
        if (State.EnterBattle(manager.CompletedLevels)) FoundationServices.PublishBattle(State.BattleKey);
    }
    internal static Dictionary<int, PlayerContentState> ExportOwnedFeatures()
    {
        var manager = NetworkSession.Instance.runDataManager; EnsureRun(manager); NativeCombat.RequireSettledCheckpoint();
        FoundationServices.CaptureFeatures(manager);
        // Even a Foundation-only party must acknowledge each owned native player.
        // An empty feature set is valid; an absent owner snapshot is not an ack.
        for (var index = 0; index < manager.playerDatas.Count; index++)
        {
            var data = manager.playerDatas[index];
            if (MultiplayerServices.IsPlayerOwner(data) && !State.Players.ContainsKey(data.playerID)) State.Players.Add(data.playerID, new());
        }
        var exported = State.Players.Where(pair => MultiplayerServices.IsPlayerOwner(FindPlayer(manager, pair.Key)))
            .ToDictionary(pair => pair.Key, pair => Clone(pair.Value));
        foreach (var value in exported.Values) foreach (var key in value.Features.Keys.Where(key => key.StartsWith("foundation:", StringComparison.Ordinal)).ToArray()) value.Features.Remove(key);
        return exported;
    }
    internal static void ImportOwnerFeatures(int id, PlayerContentState value)
    {
        var manager = NetworkSession.Instance.runDataManager; EnsureRun(manager); FindPlayer(manager, id);
        var copy = Clone(value); copy.Ownership.Clear();
        if (copy.Features.Count > 32 || copy.Features.Keys.Any(key => key.StartsWith("foundation:", StringComparison.Ordinal) || !key.Contains(':'))) throw new InvalidDataException("Invalid remote feature namespace.");
        var validation = new CheckpointEnvelope { Identity = CurrentRun(manager), Players = new() { [id] = copy } };
        FoundationServices.ValidateFeatures(validation);
        if (State.Players.TryGetValue(id, out var prior))
            foreach (var feature in prior.Features.Where(feature => feature.Key.StartsWith("foundation:", StringComparison.Ordinal))) copy.Features[feature.Key] = feature.Value;
        State.Players[id] = copy;
    }
    internal static void AcceptEnvelope(CheckpointEnvelope envelope, bool applyOwnership = true)
    {
        CheckpointStore.Validate(envelope, envelope.Identity);
        foreach (var state in envelope.Players.Values) StateProjection.RequireAvailableOwnership(state, FoundationServices.Content);
        FoundationServices.ValidateFeatures(envelope);
        Captured[SnapshotKey(envelope.Identity)] = envelope.Clone(); _store.Prepare(envelope);
        if (applyOwnership && NetworkSession.Instance.runDataManager is { } run && CurrentRun(run).RunKey == envelope.Identity.RunKey)
            foreach (var pair in envelope.Players) ApplyExternalOwnership(FindPlayer(run, pair.Key), pair.Value);
    }
    private static void ApplyExternalOwnership(PlayerData data, PlayerContentState state)
    {
        ExternalOwnershipProjection.Apply(state, FoundationServices.Content,
            (category, id, field, value) => SetExternalSlot(data, category, id, field, value));
    }
    private static bool HasExternalSlot(PlayerData data, ContentCategory category, int id, ExternalOwnershipField field) =>
        category == ContentCategory.Skill
            ? (field == ExternalOwnershipField.Level ? data.skills : data.skillOrder).ContainsKey((SkillType)id)
            : (field == ExternalOwnershipField.Level ? data.injuries : data.injuryOrder).ContainsKey((InjuryType)id);
    private static void SetExternalSlot(PlayerData data, ContentCategory category, int id, ExternalOwnershipField field, int value)
    {
        if (category == ContentCategory.Skill)
            Set(field == ExternalOwnershipField.Level ? data.skills : data.skillOrder, (SkillType)id, value);
        else Set(field == ExternalOwnershipField.Level ? data.injuries : data.injuryOrder, (InjuryType)id, value);
        // Native equipment and surgery histories remain authoritative.
    }
}

public sealed class FoundationRuntimeController : MonoBehaviour
{
    public FoundationRuntimeController(IntPtr pointer) : base(pointer) { }
    public void Update() { NativeMultiplayer.Tick(); NetworkCheckpoints.Tick(); NativePersistence.Tick(); NativeCombat.Tick(); NativeThrowing.Tick(); FoundationServices.PublishTick(); }
    public void OnApplicationQuit() => NativePersistence.Tick();
}
