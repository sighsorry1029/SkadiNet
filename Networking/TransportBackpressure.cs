using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Steamworks;

namespace SkadiNet
{
    internal static class TransportBackpressure
    {
        private static readonly Guid VerifiedClientSteamworksMvid = new Guid("9e97ea83-469d-4fb7-93f1-eafe2363e8d6");
        private static readonly Guid VerifiedDedicatedSteamworksMvid = new Guid("50e564e4-c335-4be6-b5db-4a3aaf29991a");

        private const int VanillaZdoLimitBytes = 10 * 1024;
        private const int ResultOk = 1;
        private const int ResultLimitExceeded = 25;
        private const double BackoffResetSeconds = 1.0;
        private const double CriticalAdmissionLeaseSeconds = 1.0;
        private const int MaxSocketWrapperDepth = 128;

        private static ConditionalWeakTable<object, SocketState> _states = new ConditionalWeakTable<object, SocketState>();
        private static bool _nativeReady;
        private static bool _useGameServerApi;
        private static bool _statusFailureLogged;
        private static bool _sharedDrainReadyLogged;
        private static TransportKind _verifiedTransport;

        internal static bool SharedDrainEnabled { get; private set; }

        internal static void Initialize()
        {
            _states = new ConditionalWeakTable<object, SocketState>();
            _nativeReady = false;
            _useGameServerApi = false;
            _statusFailureLogged = false;
            _sharedDrainReadyLogged = false;
            _verifiedTransport = TransportKind.None;
            SharedDrainEnabled = false;
        }

        internal static void Shutdown()
        {
            _states = new ConditionalWeakTable<object, SocketState>();
            _nativeReady = false;
            _sharedDrainReadyLogged = false;
            _verifiedTransport = TransportKind.None;
            SharedDrainEnabled = false;
        }

        internal static bool IsSupportedTarget(MethodBase target, bool logFailure)
        {
            Guid valheim = target?.Module.ModuleVersionId ?? Guid.Empty;
            Guid steamworks = typeof(EResult).Module.ModuleVersionId;
            TransportKind transport = TransportKind.None;
            if (valheim == ReflectionCache.VerifiedClientValheimMvid &&
                steamworks == VerifiedClientSteamworksMvid)
                transport = TransportKind.Client;
            else if (valheim == ReflectionCache.VerifiedDedicatedValheimMvid &&
                     steamworks == VerifiedDedicatedSteamworksMvid)
                transport = TransportKind.Dedicated;

            bool supported = transport != TransportKind.None;
            _verifiedTransport = transport;
            if (!supported && logFailure)
            {
                string valheimText = target == null ? "missing" : valheim.ToString();
                Plugin.Log?.LogWarning(
                    $"Shared Steam drain patch disabled for unverified binaries: Valheim MVID={valheimText}, Steamworks MVID={steamworks}.");
            }
            return supported;
        }

        internal static void BeginSharedDrainPatch()
        {
            _nativeReady = false;
            SharedDrainEnabled = false;
        }

        internal static bool ConfigureNativeAccess(MethodInfo nativeSend)
        {
            Type declaring = nativeSend?.DeclaringType;
            bool useGameServerApi;
            if (_verifiedTransport == TransportKind.Client && declaring == typeof(SteamNetworkingSockets))
                useGameServerApi = false;
            else if (_verifiedTransport == TransportKind.Dedicated && declaring == typeof(SteamGameServerNetworkingSockets))
                useGameServerApi = true;
            else return false;

            FieldInfo connection = ReflectionCache.ZSteamSocketConnectionField;
            _nativeReady = connection != null && connection.FieldType == typeof(HSteamNetConnection);
            if (_nativeReady)
                _useGameServerApi = useGameServerApi;
            return _nativeReady;
        }

        internal static void MarkSharedDrainEnabled()
        {
            if (!_nativeReady || _verifiedTransport == TransportKind.None) return;

            SharedDrainEnabled = true;
            if (_sharedDrainReadyLogged) return;

            _sharedDrainReadyLogged = true;
            string transport = _verifiedTransport == TransportKind.Client
                ? "client/local-host"
                : "dedicated-server";
            Plugin.Log?.LogInfo($"Shared Steam drain patch ready for the verified Valheim {transport} transport.");
        }

        internal static bool ShouldPauseZdo(object zdoPeer, double now, out int queueBytes)
        {
            queueBytes = 0;
            if (!TryGetPeerState(zdoPeer, out SocketState state)) return false;

            bool queueKnown = NetReflection.TryGetSendQueueSizeForPeer(zdoPeer, out queueBytes);
            lock (state)
            {
                bool initial = IsInitialSync(zdoPeer, state, now);
                state.ZdoLimitBytes = queueKnown
                    ? initial ? EffectiveConfig.InitialZdoTargetBytes : EffectiveConfig.NormalZdoTargetBytes
                    : VanillaZdoLimitBytes;

                if (IsCriticalAdmissionActive(state))
                {
                    return true;
                }

                if (!queueKnown)
                {
                    state.ZdoPaused = false;
                    return false;
                }

                int high = initial ? EffectiveConfig.InitialZdoHighBytes : EffectiveConfig.NormalZdoHighBytes;
                int low = initial ? EffectiveConfig.InitialZdoLowBytes : EffectiveConfig.NormalZdoLowBytes;

                if (state.ZdoPaused)
                {
                    if (queueBytes <= low)
                        state.ZdoPaused = false;
                }
                else if (queueBytes >= high)
                {
                    state.ZdoPaused = true;
                }

                return state.ZdoPaused;
            }
        }

        internal static int GetZdoQueueLimit(object zdoPeer)
        {
            if (!ModConfig.Enabled.Value ||
                !NetReflection.TryGetPeerSocket(zdoPeer, out object socket) ||
                (socket = NormalizeSocket(socket)) == null ||
                !_states.TryGetValue(socket, out SocketState state))
                return VanillaZdoLimitBytes;

            lock (state)
            {
                // Admission safety remains active even when the optional adaptive
                // scheduler is disabled: a zero budget makes vanilla SendZDOs exit.
                if (IsCriticalAdmissionActive(state)) return 0;
                if (!EffectiveConfig.SchedulerEnabled) return VanillaZdoLimitBytes;
                return Math.Max(4096, state.ZdoLimitBytes);
            }
        }

        internal static bool CanAttemptSend(object socket)
        {
            if (socket == null || !ModConfig.Enabled.Value) return true;
            if (!_states.TryGetValue(socket, out SocketState state) || state.BackoffLevel == 0) return true;

            double now = NowSeconds();
            lock (state)
            {
                if (state.Closing) return true;

                return now >= state.BackoffUntil;
            }
        }

        internal static void RecordSendResult(object socket, int resultCode, int headBytes)
        {
            if (socket == null || !ModConfig.Enabled.Value) return;

            if (resultCode == ResultOk)
            {
                if (!_states.TryGetValue(socket, out SocketState existing) || existing.BackoffLevel == 0)
                    return;

                double successAt = NowSeconds();
                lock (existing)
                {
                    if (existing.BackoffLevel > 0 && successAt - existing.LastLimitExceededAt >= BackoffResetSeconds)
                    {
                        existing.BackoffUntil = 0;
                        existing.CurrentBackoffMs = 0;
                        existing.BackoffLevel = 0;
                    }
                }
                return;
            }

            SocketState state = GetState(socket);
            double now = NowSeconds();
            lock (state)
            {
                state.LastHeadBytes = Math.Max(0, headBytes);
                state.FailuresSinceLog++;
                if (resultCode == ResultLimitExceeded)
                {
                    state.BackoffLevel = Math.Min(5, state.BackoffLevel + 1);
                    state.CurrentBackoffMs = BackoffMilliseconds(state.BackoffLevel);
                    state.BackoffUntil = now + state.CurrentBackoffMs / 1000.0;
                    state.LastLimitExceededAt = now;
                }

                // Sample native pressure only after an actual send failure. The normal
                // FIFO path performs no native status call beyond SendMessageToConnection.
                RefreshNativeStatus(socket, state);
            }
        }

        internal static bool ShouldLogSendFailure(object socket, object result)
        {
            if (socket == null || !ModConfig.Enabled.Value) return true;

            SocketState state = GetState(socket);
            string message = null;
            string resultName = result?.ToString() ?? "Unknown";
            double now = NowSeconds();
            lock (state)
            {
                if (now < state.NextFailureLogAt && string.Equals(state.LastLoggedResult, resultName, StringComparison.Ordinal))
                {
                    state.SuppressedFailureLogs++;
                    return false;
                }

                state.LastLoggedResult = resultName;
                state.NextFailureLogAt = now + EffectiveConfig.BackpressureSummarySeconds;
                NativeStatus native = state.NativeStatus;
                message =
                    $"event=SteamBackpressure result={resultName} headBytes={state.LastHeadBytes} nativeStatusKnown={state.NativeStatusKnown} " +
                    $"pendingReliable={native.PendingReliable} pendingUnreliable={native.PendingUnreliable} " +
                    $"sentUnackedReliable={native.SentUnackedReliable} sendRate={native.SendRateBytesPerSecond} " +
                    $"queueTimeUs={native.QueueTimeMicroseconds} backoffMs={state.CurrentBackoffMs} " +
                    $"failures={state.FailuresSinceLog} suppressed={state.SuppressedFailureLogs}";
                state.FailuresSinceLog = 0;
                state.SuppressedFailureLogs = 0;
            }

            Plugin.Log?.LogWarning(message);
            return false;
        }

        internal static void BeginClose(object socket)
        {
            if (socket == null) return;
            SocketState state = GetState(socket);
            lock (state) state.Closing = true;
        }

        internal static void EndClose(object socket)
        {
            if (socket != null) _states.Remove(socket);
        }

        internal static void ClearPeer(object peer)
        {
            if (NetReflection.TryGetPeerSocket(peer, out object socket) &&
                (socket = NormalizeSocket(socket)) != null)
                _states.Remove(socket);
        }

        internal static object NormalizeSocket(object socket)
        {
            object current = socket;
            object cycleCheckpoint = socket;
            int cyclePower = 1;
            int cycleLength = 0;
            for (int depth = 0; current != null && depth < MaxSocketWrapperDepth; depth++)
            {
                if (ReflectionCache.ZSteamSocketType?.IsInstanceOfType(current) == true)
                    return current;

                try
                {
                    FieldInfo originalField = ReflectionCache.CachedField(current.GetType(), "Original");
                    object next = originalField?.GetValue(current);
                    if (next == null) return null;
                    current = next;

                    // Allocation-free Brent cycle detection. ServerSync is embedded
                    // by many mods, so a valid admission chain can be dozens of
                    // wrappers deep during PeerInfo.
                    cycleLength++;
                    if (ReferenceEquals(current, cycleCheckpoint)) return null;
                    if (cycleLength == cyclePower)
                    {
                        cycleCheckpoint = current;
                        cyclePower = Math.Min(MaxSocketWrapperDepth, cyclePower * 2);
                        cycleLength = 0;
                    }
                }
                catch { return null; }
            }

            return ReflectionCache.ZSteamSocketType?.IsInstanceOfType(current) == true ? current : null;
        }

        internal static bool TryGetAdmissionPressure(
            object socket,
            out int managedBytes,
            out int pendingBytes,
            out int sentUnackedBytes)
        {
            managedBytes = 0;
            pendingBytes = 0;
            sentUnackedBytes = 0;

            object canonical = NormalizeSocket(socket);
            if (!_nativeReady || !SharedDrainEnabled || canonical == null ||
                ReflectionCache.ZSteamSocketSendQueueField?.FieldType != typeof(Queue<byte[]>))
                return false;

            try
            {
                if (!(ReflectionCache.ZSteamSocketSendQueueField.GetValue(canonical) is Queue<byte[]> queue))
                    return false;

                long managedTotal = 0;
                foreach (byte[] package in queue)
                    managedTotal += package?.Length ?? 0;

                if (!TryReadNativeStatus(canonical, out NativeStatus native)) return false;

                managedBytes = (int)Math.Min(int.MaxValue, Math.Max(0L, managedTotal));
                pendingBytes = (int)Math.Min(
                    int.MaxValue,
                    Math.Max(0L, (long)native.PendingReliable + native.PendingUnreliable));
                sentUnackedBytes = Math.Max(0, native.SentUnackedReliable);
                return true;
            }
            catch { return false; }
        }

        internal static void TouchCriticalAdmission(object socket)
        {
            object canonical = NormalizeSocket(socket);
            if (canonical == null) return;

            SocketState state = GetState(canonical);
            lock (state)
                state.CriticalAdmissionUntil = NowSeconds() + CriticalAdmissionLeaseSeconds;
        }

        private static bool TryGetPeerState(object peer, out SocketState state)
        {
            state = null;
            if (!NetReflection.TryGetPeerSocket(peer, out object socket)) return false;
            socket = NormalizeSocket(socket);
            if (socket == null) return false;
            state = GetState(socket);
            return true;
        }

        private static bool IsCriticalAdmissionActive(SocketState state)
        {
            if (state.CriticalAdmissionUntil <= 0) return false;
            if (NowSeconds() < state.CriticalAdmissionUntil) return true;

            state.CriticalAdmissionUntil = 0;
            return false;
        }

        private static SocketState GetState(object socket)
        {
            return _states.GetValue(socket, CreateState);
        }

        private static SocketState CreateState(object _)
        {
            return new SocketState();
        }

        private static bool IsInitialSync(object peer, SocketState state, double now)
        {
            if (!NetReflection.TryIsCharacterReady(peer, out bool ready) || !ready)
            {
                state.CharacterReadyAt = 0;
                return true;
            }

            if (state.CharacterReadyAt <= 0)
                state.CharacterReadyAt = now;
            return now - state.CharacterReadyAt < EffectiveConfig.InitialSyncGraceSeconds;
        }

        private static void RefreshNativeStatus(object socket, SocketState state)
        {
            if (!_nativeReady) return;

            state.NativeStatusKnown = TryReadNativeStatus(socket, out NativeStatus snapshot);
            if (state.NativeStatusKnown)
            {
                state.NativeStatus = snapshot;
                return;
            }

            if (!_statusFailureLogged)
            {
                _statusFailureLogged = true;
                Plugin.Log?.LogWarning("Steam realtime status query failed; shared drain remains active and native telemetry may be incomplete.");
            }
        }

        private static bool TryReadNativeStatus(object socket, out NativeStatus snapshot)
        {
            snapshot = default;
            try
            {
                object rawConnection = ReflectionCache.ZSteamSocketConnectionField?.GetValue(socket);
                if (!(rawConnection is HSteamNetConnection connection) || connection == HSteamNetConnection.Invalid)
                    return false;

                var status = default(SteamNetConnectionRealTimeStatus_t);
                var lane = default(SteamNetConnectionRealTimeLaneStatus_t);
                EResult result = _useGameServerApi
                    ? SteamGameServerNetworkingSockets.GetConnectionRealTimeStatus(connection, ref status, 0, ref lane)
                    : SteamNetworkingSockets.GetConnectionRealTimeStatus(connection, ref status, 0, ref lane);
                if (result != EResult.k_EResultOK) return false;

                snapshot = new NativeStatus
                {
                    PendingReliable = Math.Max(0, status.m_cbPendingReliable),
                    PendingUnreliable = Math.Max(0, status.m_cbPendingUnreliable),
                    SentUnackedReliable = Math.Max(0, status.m_cbSentUnackedReliable),
                    SendRateBytesPerSecond = Math.Max(0, status.m_nSendRateBytesPerSecond),
                    QueueTimeMicroseconds = Math.Max(0, status.m_usecQueueTime.m_SteamNetworkingMicroseconds)
                };
                return true;
            }
            catch { return false; }
        }

        private static int BackoffMilliseconds(int level)
        {
            switch (level)
            {
                case 1: return 16;
                case 2: return 32;
                case 3: return 64;
                case 4: return 128;
                default: return 250;
            }
        }

        private static double NowSeconds()
        {
            return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        }

        private enum TransportKind
        {
            None,
            Client,
            Dedicated
        }

        private struct NativeStatus
        {
            internal int PendingReliable;
            internal int PendingUnreliable;
            internal int SentUnackedReliable;
            internal int SendRateBytesPerSecond;
            internal long QueueTimeMicroseconds;
        }

        private sealed class SocketState
        {
            internal int ZdoLimitBytes = VanillaZdoLimitBytes;
            internal bool ZdoPaused;
            internal double CharacterReadyAt;
            internal double CriticalAdmissionUntil;
            internal NativeStatus NativeStatus;
            internal bool NativeStatusKnown;
            internal volatile int BackoffLevel;
            internal int CurrentBackoffMs;
            internal double BackoffUntil;
            internal double LastLimitExceededAt;
            internal int LastHeadBytes;
            internal int FailuresSinceLog;
            internal int SuppressedFailureLogs;
            internal string LastLoggedResult;
            internal double NextFailureLogAt;
            internal bool Closing;
        }
    }

    [HarmonyPatch]
    internal static class ZSteamSocketSendQueueBackpressurePatch
    {
        private static MethodBase TargetMethod()
        {
            Type socket = ReflectionCache.ZSteamSocketType ?? AccessTools.TypeByName("ZSteamSocket");
            return socket == null ? null : AccessTools.Method(socket, "SendQueuedPackages", Type.EmptyTypes);
        }

        [HarmonyPrepare]
        private static bool Prepare()
        {
            return TransportBackpressure.IsSupportedTarget(TargetMethod(), true);
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            TransportBackpressure.BeginSharedDrainPatch();
            var original = new List<CodeInstruction>(instructions);
            var codes = new List<CodeInstruction>(original);

            int peekIndex = UniqueCall(codes, "Peek");
            int sendIndex = UniqueCall(codes, "SendMessageToConnection");
            int freeIndex = UniqueCall(codes, "FreeHGlobal");
            int dequeueIndex = UniqueCall(codes, "Dequeue");
            int logIndex = UniqueString(codes, "Failed to send data ");

            int headStoreIndex = peekIndex >= 0 ? NextStore(codes, peekIndex + 1) : -1;
            int resultStoreIndex = sendIndex >= 0 ? NextStore(codes, sendIndex + 1) : -1;
            int headLocal = headStoreIndex >= 0 ? StoreLocalIndex(codes[headStoreIndex]) : -1;
            int resultLocal = resultStoreIndex >= 0 ? StoreLocalIndex(codes[resultStoreIndex]) : -1;
            MethodInfo nativeSend = sendIndex >= 0 ? codes[sendIndex].operand as MethodInfo : null;

            bool valid = peekIndex >= 0 && sendIndex > headStoreIndex && freeIndex > resultStoreIndex &&
                         dequeueIndex > freeIndex && logIndex > dequeueIndex && headLocal >= 0 && resultLocal >= 0 &&
                         nativeSend?.ReturnType.IsEnum == true &&
                         Enum.GetUnderlyingType(nativeSend.ReturnType) == typeof(int) &&
                         TransportBackpressure.ConfigureNativeAccess(nativeSend);
            if (!valid)
            {
                Plugin.Log?.LogWarning("Shared Steam drain patch skipped: SendQueuedPackages IL anchors did not match the verified target.");
                return original;
            }

            InsertFailureLogGate(codes, logIndex, resultLocal, nativeSend.ReturnType, generator);
            InsertResultRecorder(codes, freeIndex + 1, headLocal, resultLocal);
            InsertAttemptGate(codes, headStoreIndex + 1, generator);

            TransportBackpressure.MarkSharedDrainEnabled();
            return codes;
        }

        private static void InsertAttemptGate(List<CodeInstruction> codes, int index, ILGenerator generator)
        {
            Label proceed = generator.DefineLabel();
            codes[index].labels.Add(proceed);
            codes.InsertRange(index, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(TransportBackpressure), nameof(TransportBackpressure.CanAttemptSend))),
                new CodeInstruction(OpCodes.Brtrue, proceed),
                new CodeInstruction(OpCodes.Ret)
            });
        }

        private static void InsertResultRecorder(List<CodeInstruction> codes, int index, int headLocal, int resultLocal)
        {
            codes.InsertRange(index, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                LoadLocal(resultLocal),
                new CodeInstruction(OpCodes.Conv_I4),
                LoadLocal(headLocal),
                new CodeInstruction(OpCodes.Ldlen),
                new CodeInstruction(OpCodes.Conv_I4),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(TransportBackpressure), nameof(TransportBackpressure.RecordSendResult)))
            });
        }

        private static void InsertFailureLogGate(List<CodeInstruction> codes, int index, int resultLocal, Type resultType, ILGenerator generator)
        {
            CodeInstruction originalLogStart = codes[index];
            Label log = generator.DefineLabel();
            var gateStart = new CodeInstruction(OpCodes.Ldarg_0);
            gateStart.labels.AddRange(originalLogStart.labels);
            gateStart.blocks.AddRange(originalLogStart.blocks);
            originalLogStart.labels.Clear();
            originalLogStart.blocks.Clear();
            originalLogStart.labels.Add(log);

            codes.InsertRange(index, new[]
            {
                gateStart,
                LoadLocal(resultLocal),
                new CodeInstruction(OpCodes.Box, resultType),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(TransportBackpressure), nameof(TransportBackpressure.ShouldLogSendFailure))),
                new CodeInstruction(OpCodes.Brtrue, log),
                new CodeInstruction(OpCodes.Ret)
            });
        }

        private static int UniqueCall(IList<CodeInstruction> codes, string methodName)
        {
            int found = -1;
            for (int i = 0; i < codes.Count; i++)
            {
                if (!(codes[i].operand is MethodInfo method) || method.Name != methodName) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        private static int UniqueString(IList<CodeInstruction> codes, string value)
        {
            int found = -1;
            for (int i = 0; i < codes.Count; i++)
            {
                if (!(codes[i].operand is string text) || text != value) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        private static int NextStore(IList<CodeInstruction> codes, int start)
        {
            for (int i = start; i < Math.Min(codes.Count, start + 3); i++)
            {
                if (StoreLocalIndex(codes[i]) >= 0) return i;
            }
            return -1;
        }

        private static int StoreLocalIndex(CodeInstruction code)
        {
            if (code.opcode == OpCodes.Stloc_0) return 0;
            if (code.opcode == OpCodes.Stloc_1) return 1;
            if (code.opcode == OpCodes.Stloc_2) return 2;
            if (code.opcode == OpCodes.Stloc_3) return 3;
            if (code.opcode != OpCodes.Stloc && code.opcode != OpCodes.Stloc_S) return -1;
            if (code.operand is LocalBuilder local) return local.LocalIndex;
            if (code.operand is int index) return index;
            if (code.operand is byte shortIndex) return shortIndex;
            return -1;
        }

        private static CodeInstruction LoadLocal(int index)
        {
            switch (index)
            {
                case 0: return new CodeInstruction(OpCodes.Ldloc_0);
                case 1: return new CodeInstruction(OpCodes.Ldloc_1);
                case 2: return new CodeInstruction(OpCodes.Ldloc_2);
                case 3: return new CodeInstruction(OpCodes.Ldloc_3);
                default: return new CodeInstruction(index <= byte.MaxValue ? OpCodes.Ldloc_S : OpCodes.Ldloc, index);
            }
        }
    }

    [HarmonyPatch]
    internal static class ZSteamSocketCloseBackpressurePatch
    {
        private static MethodBase TargetMethod()
        {
            Type socket = ReflectionCache.ZSteamSocketType ?? AccessTools.TypeByName("ZSteamSocket");
            return socket == null ? null : AccessTools.Method(socket, "Close", Type.EmptyTypes);
        }

        [HarmonyPrepare]
        private static bool Prepare()
        {
            return TransportBackpressure.IsSupportedTarget(TargetMethod(), false);
        }

        private static void Prefix(object __instance)
        {
            TransportBackpressure.BeginClose(__instance);
        }

        private static Exception Finalizer(object __instance, Exception __exception)
        {
            TransportBackpressure.EndClose(__instance);
            return __exception;
        }
    }
}
