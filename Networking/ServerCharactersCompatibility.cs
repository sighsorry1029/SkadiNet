using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;

namespace SkadiNet
{
    internal static class ServerCharactersCompatibility
    {
        internal const string PluginGuid = "org.bepinex.plugins.servercharacters";

        private const string PlayerProfileEvent = "ServerCharacters PlayerProfile";
        private const int QueueThresholdBytes = 20000;
        private const int ManagedAdmissionBytes = 16 * 1024;
        private const int NativePendingAdmissionBytes = 128 * 1024;

        private static readonly object TargetLock = new object();
        private static MethodBase _target;
        private static FieldInfo _closureField;
        private static FieldInfo _eventNameField;
        private static FieldInfo _peerField;
        private static Func<object, int> _getQueueSize;
        private static Func<object, bool> _isConnected;
        private static bool _targetSearched;
        private static bool _patchActive;
        private static bool _warningLogged;
        private static bool _readyLogged;

        internal static bool PatchActive => _patchActive;

        internal static MethodBase FindTarget()
        {
            lock (TargetLock)
            {
                if (_targetSearched) return _target;
                _targetSearched = true;

                try { return FindTargetCore(); }
                catch (Exception ex)
                {
                    _target = null;
                    WarnOnce($"ServerCharacters admission patch disabled: target inspection failed ({ex.GetType().Name}).");
                    return null;
                }
            }
        }

        private static MethodBase FindTargetCore()
        {
            if (!Chainloader.PluginInfos.TryGetValue(PluginGuid, out PluginInfo plugin) ||
                plugin?.Instance == null)
                return null;

            Assembly assembly = plugin.Instance.GetType().Assembly;
            MethodBase match = null;
            FieldInfo matchClosure = null;
            FieldInfo matchEvent = null;
            FieldInfo matchPeer = null;
            MethodInfo matchQueueMethod = null;

            foreach (Type type in GetTypes(assembly))
            {
                if (!IsNestedUnderShared(type) ||
                    !TryFindClosureAccess(type, out FieldInfo closure, out FieldInfo eventName, out FieldInfo peer))
                    continue;

                MethodInfo moveNext = type.GetMethod(
                    "MoveNext",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    null,
                    Type.EmptyTypes,
                    null);
                if (moveNext?.ReturnType != typeof(bool) || moveNext.GetMethodBody() == null) continue;

                try
                {
                    List<CodeInstruction> codes = PatchProcessor.GetOriginalInstructions(moveNext);
                    if (!TryValidate(codes, closure, eventName, peer, out int queueCall)) continue;
                    matchQueueMethod = codes[queueCall].operand as MethodInfo;
                }
                catch
                {
                    continue;
                }

                if (match != null)
                {
                    WarnOnce("ServerCharacters admission patch disabled: more than one semantic target matched.");
                    return null;
                }

                match = moveNext;
                matchClosure = closure;
                matchEvent = eventName;
                matchPeer = peer;
            }

            if (match == null)
            {
                WarnOnce("ServerCharacters admission patch disabled: no unique PlayerProfile queue-wait target matched.");
                return null;
            }

            _target = match;
            _closureField = matchClosure;
            _eventNameField = matchEvent;
            _peerField = matchPeer;
            MethodInfo isConnected = AccessTools.Method(ReflectionCache.ZSteamSocketType, "IsConnected", Type.EmptyTypes);
            _getQueueSize = ReflectionDelegateFactory.Int32InstanceMethod(matchQueueMethod);
            _isConnected = ReflectionDelegateFactory.BooleanInstanceMethod(isConnected);
            if (_getQueueSize == null || _isConnected == null)
            {
                _target = null;
                WarnOnce("ServerCharacters admission patch disabled: socket accessors could not be compiled.");
            }
            return _target;
        }

        internal static IEnumerable<CodeInstruction> Transpile(
            MethodBase originalMethod,
            IEnumerable<CodeInstruction> instructions)
        {
            _patchActive = false;
            var original = new List<CodeInstruction>(instructions);
            int queueCall = -1;
            bool valid = false;
            try
            {
                valid = originalMethod != null && originalMethod == _target &&
                        TryValidate(original, _closureField, _eventNameField, _peerField, out queueCall);
            }
            catch { }

            if (!valid)
            {
                WarnOnce("ServerCharacters admission patch skipped: runtime IL no longer matches the verified semantic target.");
                return original;
            }

            MethodInfo helper = AccessTools.Method(
                typeof(ServerCharactersCompatibility),
                nameof(GetAdmissionMetric));
            if (helper == null)
            {
                WarnOnce("ServerCharacters admission patch skipped: admission helper is unavailable.");
                return original;
            }

            CodeInstruction oldCall = original[queueCall];
            var loadIterator = new CodeInstruction(OpCodes.Ldarg_0);
            loadIterator.labels.AddRange(oldCall.labels);
            loadIterator.blocks.AddRange(oldCall.blocks);

            oldCall.labels.Clear();
            oldCall.blocks.Clear();
            original.Insert(queueCall, loadIterator);
            original[queueCall + 1] = new CodeInstruction(OpCodes.Call, helper);

            _patchActive = true;
            if (!_readyLogged)
            {
                _readyLogged = true;
                Plugin.Log?.LogInfo("ServerCharacters PlayerProfile admission patch installed from verified semantic anchors.");
            }
            return original;
        }

        internal static int GetAdmissionMetric(object socketObject, object iterator)
        {
            if (socketObject == null || _getQueueSize == null || _isConnected == null) return int.MaxValue;

            if (!_patchActive ||
                !ModConfig.Enabled.Value ||
                !TransportBackpressure.SharedDrainEnabled ||
                !NetReflection.IsDedicatedServer() ||
                !TryGetEventName(iterator, out string eventName) ||
                !string.Equals(eventName, PlayerProfileEvent, StringComparison.Ordinal))
                return _getQueueSize(socketObject);

            object canonical = TransportBackpressure.NormalizeSocket(socketObject);
            if (canonical == null) return _getQueueSize(socketObject);

            bool connected;
            try { connected = _isConnected(canonical); }
            catch { return _getQueueSize(socketObject); }
            if (!connected) return _getQueueSize(socketObject);

            // Read the canonical queue once. On failure, preserve ServerCharacters'
            // original metric; on success this reconstructs the same metric while
            // allowing sent-but-unacknowledged bytes to be excluded from admission.
            if (!TransportBackpressure.TryGetAdmissionPressure(
                    canonical,
                    out int managedBytes,
                    out int pendingBytes,
                    out int sentUnackedBytes))
                return _getQueueSize(socketObject);

            int upstream = SaturatingSum(managedBytes, pendingBytes, sentUnackedBytes);

            if (upstream <= QueueThresholdBytes)
            {
                // Keep routine ZDO production quiet while the profile fragment is
                // enqueued. The lease expires without lifecycle bookkeeping.
                TransportBackpressure.TouchCriticalAdmission(canonical);
                return upstream;
            }

            // A known-busy socket also receives the lease so routine ZDOs stop
            // competing while the external wait condition drains.
            TransportBackpressure.TouchCriticalAdmission(canonical);
            return managedBytes <= ManagedAdmissionBytes && pendingBytes <= NativePendingAdmissionBytes
                ? 0
                : upstream;
        }

        private static int SaturatingSum(int first, int second, int third)
        {
            long total = Math.Max(0L, first) + Math.Max(0L, second) + Math.Max(0L, third);
            return (int)Math.Min(int.MaxValue, total);
        }

        private static bool TryGetEventName(object iterator, out string eventName)
        {
            eventName = null;
            if (iterator == null || _eventNameField == null) return false;

            try
            {
                object container = _closureField == null ? iterator : _closureField.GetValue(iterator);
                eventName = container == null ? null : _eventNameField.GetValue(container) as string;
                return eventName != null;
            }
            catch { return false; }
        }

        private static bool TryValidate(
            IList<CodeInstruction> codes,
            FieldInfo closure,
            FieldInfo eventName,
            FieldInfo peer,
            out int queueCall)
        {
            queueCall = -1;
            if (codes == null || eventName == null || peer == null || ReflectionCache.PeerSocketField == null)
                return false;

            int queueCalls = 0;
            int thresholdConstants = 0;
            int timeoutConstants = 0;
            int timeCalls = 0;
            int timeoutStrings = 0;
            int errorStrings = 0;
            int rpcInvokes = 0;
            int disconnectCalls = 0;
            int thresholdIndex = -1;
            int errorStringIndex = -1;
            int rpcInvokeIndex = -1;
            int disconnectIndex = -1;
            int timeoutStringIndex = -1;
            int firstTimeIndex = -1;
            int secondTimeIndex = -1;
            int timeoutStartIndex = -1;
            bool timeoutStartFound = false;

            for (int i = 0; i < codes.Count; i++)
            {
                CodeInstruction code = codes[i];
                if (code.operand is MethodInfo method)
                {
                    if (IsQueueSizeCall(method))
                    {
                        queueCalls++;
                        queueCall = i;
                    }
                    if (method.DeclaringType == typeof(UnityEngine.Time) && method.Name == "get_time")
                    {
                        timeCalls++;
                        if (firstTimeIndex < 0) firstTimeIndex = i;
                        else if (secondTimeIndex < 0) secondTimeIndex = i;
                        int constant = NextMeaningful(codes, i + 1);
                        int add = constant >= 0 ? NextMeaningful(codes, constant + 1) : -1;
                        if (constant >= 0 && IsFloatConstant(codes[constant], 30f) &&
                            add >= 0 && codes[add].opcode == OpCodes.Add)
                        {
                            timeoutStartFound = true;
                            timeoutStartIndex = i;
                        }
                    }
                    if (method.Name == "Invoke" && method.DeclaringType == ReflectionCache.ZRpcType)
                    {
                        rpcInvokes++;
                        rpcInvokeIndex = i;
                    }
                    if (method.Name == "Disconnect" && method.DeclaringType == ReflectionCache.ZNetType)
                    {
                        disconnectCalls++;
                        disconnectIndex = i;
                    }
                }

                if (LoadsInt(code, QueueThresholdBytes))
                {
                    thresholdConstants++;
                    thresholdIndex = i;
                }
                if (IsFloatConstant(code, 30f)) timeoutConstants++;
                if (code.operand is string text)
                {
                    if (text.IndexOf("Compressed data sending for event", StringComparison.Ordinal) >= 0 &&
                        text.IndexOf("timed out after 30 seconds", StringComparison.Ordinal) >= 0)
                    {
                        timeoutStrings++;
                        timeoutStringIndex = i;
                    }
                    if (text == "Error")
                    {
                        errorStrings++;
                        errorStringIndex = i;
                    }
                }
            }

            if (queueCalls != 1 || thresholdConstants != 1 || timeoutConstants != 1 ||
                timeCalls != 2 || timeoutStrings != 1 || errorStrings != 1 || rpcInvokes != 1 ||
                disconnectCalls != 1 || !timeoutStartFound || thresholdIndex <= queueCall ||
                errorStringIndex < 0 || rpcInvokeIndex <= errorStringIndex || disconnectIndex <= rpcInvokeIndex)
                return false;

            int timeoutCheckIndex = firstTimeIndex == timeoutStartIndex ? secondTimeIndex : firstTimeIndex;
            if (timeoutStartIndex < 0 || timeoutCheckIndex <= timeoutStartIndex ||
                timeoutStringIndex <= timeoutCheckIndex || errorStringIndex <= timeoutStringIndex ||
                queueCall <= disconnectIndex)
                return false;

            int branch = NextMeaningful(codes, thresholdIndex + 1);
            if (branch < 0 || codes[branch].opcode.FlowControl != FlowControl.Cond_Branch)
                return false;
            if (FindBranchTarget(codes, codes[branch]) != timeoutCheckIndex)
                return false;

            // Roslyn normally caches the display-class reference in a local near
            // the start of MoveNext, then loads that local at the queue check.
            // Verify that the iterator really owns the expected closure without
            // requiring a particular local layout from one compiler version.
            int closureIndex = closure == null ? 0 : FindField(codes, closure, 0, queueCall);
            int peerIndex = FindField(codes, peer, queueCall - 6, queueCall);
            int socketIndex = FindField(codes, ReflectionCache.PeerSocketField, queueCall - 6, queueCall);
            return peerIndex >= 0 && socketIndex > peerIndex && socketIndex < queueCall &&
                   (closure == null || closureIndex >= 0 && closureIndex < queueCall);
        }

        private static bool TryFindClosureAccess(
            Type iteratorType,
            out FieldInfo closure,
            out FieldInfo eventName,
            out FieldInfo peer)
        {
            closure = null;
            eventName = null;
            peer = null;
            if (iteratorType == null || ReflectionCache.ZNetPeerType == null) return false;

            FieldInfo[] iteratorFields = iteratorType.GetFields(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (TryFindEventAndPeer(iteratorFields, out eventName, out peer)) return true;

            foreach (FieldInfo field in iteratorFields)
            {
                Type containerType = field.FieldType;
                if (containerType == null || containerType.Assembly != iteratorType.Assembly) continue;

                FieldInfo[] containerFields = containerType.GetFields(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (!TryFindEventAndPeer(containerFields, out FieldInfo nestedEvent, out FieldInfo nestedPeer))
                    continue;

                if (closure != null) return false;
                closure = field;
                eventName = nestedEvent;
                peer = nestedPeer;
            }

            return closure != null;
        }

        private static bool TryFindEventAndPeer(
            IEnumerable<FieldInfo> fields,
            out FieldInfo eventName,
            out FieldInfo peer)
        {
            eventName = null;
            peer = null;
            foreach (FieldInfo field in fields)
            {
                if (field.FieldType == typeof(string) &&
                    field.Name.IndexOf("event", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (eventName != null) return false;
                    eventName = field;
                }
                if (field.FieldType == ReflectionCache.ZNetPeerType &&
                    field.Name.IndexOf("peer", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (peer != null) return false;
                    peer = field;
                }
            }
            return eventName != null && peer != null;
        }

        private static bool IsNestedUnderShared(Type type)
        {
            for (Type current = type; current != null; current = current.DeclaringType)
            {
                if (current.FullName == "ServerCharacters.Shared") return true;
            }
            return false;
        }

        private static IEnumerable<Type> GetTypes(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                var available = new List<Type>();
                foreach (Type type in ex.Types)
                    if (type != null) available.Add(type);
                return available;
            }
            catch { return Array.Empty<Type>(); }
        }

        private static bool IsQueueSizeCall(MethodInfo method)
        {
            return method != null &&
                   method.Name == "GetSendQueueSize" &&
                   method.ReturnType == typeof(int) &&
                   method.GetParameters().Length == 0 &&
                   method.DeclaringType?.Name == "ISocket";
        }

        private static int FindField(IList<CodeInstruction> codes, FieldInfo field, int start, int end)
        {
            if (field == null) return -1;
            for (int i = Math.Max(0, start); i < Math.Min(codes.Count, end); i++)
                if (Equals(codes[i].operand, field)) return i;
            return -1;
        }

        private static int NextMeaningful(IList<CodeInstruction> codes, int start)
        {
            for (int i = Math.Max(0, start); i < codes.Count; i++)
                if (codes[i].opcode != OpCodes.Nop) return i;
            return -1;
        }

        private static int FindBranchTarget(IList<CodeInstruction> codes, CodeInstruction branch)
        {
            if (branch?.operand is CodeInstruction targetInstruction)
            {
                for (int i = 0; i < codes.Count; i++)
                    if (ReferenceEquals(codes[i], targetInstruction)) return i;
                return -1;
            }

            if (!(branch?.operand is Label targetLabel)) return -1;
            for (int i = 0; i < codes.Count; i++)
            {
                foreach (Label label in codes[i].labels)
                    if (label.Equals(targetLabel)) return i;
            }
            return -1;
        }

        private static bool LoadsInt(CodeInstruction code, int value)
        {
            if (code.opcode == OpCodes.Ldc_I4 && code.operand is int i) return i == value;
            if (code.opcode == OpCodes.Ldc_I4_S && code.operand is sbyte b) return b == value;
            return false;
        }

        private static bool IsFloatConstant(CodeInstruction code, float value)
        {
            return code.opcode == OpCodes.Ldc_R4 && code.operand is float f && Math.Abs(f - value) < 0.001f;
        }

        private static void WarnOnce(string message)
        {
            if (_warningLogged) return;
            _warningLogged = true;
            Plugin.Log?.LogWarning(message);
        }
    }

    [HarmonyPatch]
    internal static class ServerCharactersQueueAdmissionPatch
    {
        [HarmonyTargetMethods]
        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodBase target = ServerCharactersCompatibility.FindTarget();
            if (target != null) yield return target;
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(
            MethodBase __originalMethod,
            IEnumerable<CodeInstruction> instructions)
        {
            return ServerCharactersCompatibility.Transpile(__originalMethod, instructions);
        }
    }
}
