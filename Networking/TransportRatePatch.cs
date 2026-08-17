using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;

namespace SkadiNet
{
    [HarmonyPatch]
    internal static class ZSteamSocketRegisterGlobalCallbacksTransportPolicyPatch
    {
        private const int VanillaSteamSendRateBytes = 153600;
        private const int VanillaSteamSendBufferBytes = 512 * 1024;
        private const int FixedSteamSendRateBytes = 50_000_000;
        private const int FixedSteamSendBufferBytes = 100_000_000;
        private const int MaxPolicyUpdateAttempts = 3;
        private const double PolicyUpdateRetrySeconds = 1.0;
        private static int _policyUpdateRequested;
        private static int _policyUpdateAttemptsRemaining;
        private static double _nextPolicyUpdateTime;
        private static MethodInfo _setConfigValue;
        private static bool _policyAppliedLogged;
        private static bool _policyFailureLogged;

        internal static void Initialize()
        {
            if (ModConfig.Enabled == null) return;
            Interlocked.Exchange(ref _policyUpdateRequested, 0);
            _policyUpdateAttemptsRemaining = 0;
            _nextPolicyUpdateTime = 0;
            _policyAppliedLogged = false;
            _policyFailureLogged = false;
            ModConfig.Enabled.SettingChanged -= OnEnabledChanged;
            ModConfig.Enabled.SettingChanged += OnEnabledChanged;
        }

        internal static void Shutdown()
        {
            if (ModConfig.Enabled != null)
                ModConfig.Enabled.SettingChanged -= OnEnabledChanged;
            Interlocked.Exchange(ref _policyUpdateRequested, 0);
            _policyUpdateAttemptsRemaining = 0;
            _nextPolicyUpdateTime = 0;
            ApplyTransportPolicy(VanillaSteamSendRateBytes, VanillaSteamSendBufferBytes);
        }

        internal static void ApplyPendingPolicy()
        {
            if (Interlocked.Exchange(ref _policyUpdateRequested, 0) != 0)
            {
                _policyUpdateAttemptsRemaining = MaxPolicyUpdateAttempts;
                _nextPolicyUpdateTime = 0;
            }

            if (_policyUpdateAttemptsRemaining <= 0) return;
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            if (now < _nextPolicyUpdateTime) return;

            if (ApplyCurrentPolicy())
            {
                _policyUpdateAttemptsRemaining = 0;
                return;
            }

            _policyUpdateAttemptsRemaining--;
            if (_policyUpdateAttemptsRemaining > 0)
                _nextPolicyUpdateTime = now + PolicyUpdateRetrySeconds;
            else
                LogPolicyFailureOnce();
        }

        private static void OnEnabledChanged(object sender, EventArgs args)
        {
            RequestPolicyUpdate();
        }

        private static bool ApplyCurrentPolicy()
        {
            bool applied = ApplyTransportPolicy(CurrentSendRateBytes, CurrentSendBufferBytes);
            if (applied && ModConfig.Enabled.Value && !_policyAppliedLogged)
            {
                _policyAppliedLogged = true;
                Plugin.Log?.LogInfo(
                    $"Steam transport policy applied via {_setConfigValue?.DeclaringType?.FullName}: " +
                    $"sendRate={FixedSteamSendRateBytes}, sendBuffer={FixedSteamSendBufferBytes}.");
            }
            return applied;
        }

        private static void RequestPolicyUpdate()
        {
            if (_setConfigValue != null)
                Interlocked.Exchange(ref _policyUpdateRequested, 1);
        }

        private static void LogPolicyFailureOnce()
        {
            if (_policyFailureLogged) return;
            _policyFailureLogged = true;
            Plugin.Log?.LogWarning(
                $"Could not apply all Steam transport settings via {_setConfigValue?.DeclaringType?.FullName ?? "unknown API"} after repeated attempts.");
        }

        private static bool ApplyTransportPolicy(int sendRateBytes, int sendBufferBytes)
        {
            try
            {
                MethodInfo setConfigValue = _setConfigValue;
                ParameterInfo[] parameters = setConfigValue?.GetParameters();
                if (parameters == null || parameters.Length != 5) return false;

                Type valueType = parameters[0].ParameterType;
                Type scopeType = parameters[1].ParameterType;
                Type dataType = parameters[3].ParameterType;

                object sendRateMin = Enum.Parse(valueType, "k_ESteamNetworkingConfig_SendRateMin");
                object sendRateMax = Enum.Parse(valueType, "k_ESteamNetworkingConfig_SendRateMax");
                object sendBufferSize = Enum.Parse(valueType, "k_ESteamNetworkingConfig_SendBufferSize");
                object globalScope = Enum.Parse(scopeType, "k_ESteamNetworkingConfig_Global");
                object int32Type = Enum.Parse(dataType, "k_ESteamNetworkingConfig_Int32");

                bool minUpdated = SetInt32ConfigValue(
                    setConfigValue, sendRateMin, globalScope, int32Type, sendRateBytes);
                bool maxUpdated = SetInt32ConfigValue(
                    setConfigValue, sendRateMax, globalScope, int32Type, sendRateBytes);
                bool bufferUpdated = SetInt32ConfigValue(
                    setConfigValue, sendBufferSize, globalScope, int32Type, sendBufferBytes);
                return minUpdated && maxUpdated && bufferUpdated;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool SetInt32ConfigValue(
            MethodInfo setConfigValue,
            object value,
            object scope,
            object dataType,
            int setting)
        {
            GCHandle settingHandle = default;
            try
            {
                settingHandle = GCHandle.Alloc(setting, GCHandleType.Pinned);
                object[] args =
                {
                    value,
                    scope,
                    IntPtr.Zero,
                    dataType,
                    settingHandle.AddrOfPinnedObject()
                };
                return setConfigValue.Invoke(null, args) is bool updated && updated;
            }
            finally
            {
                if (settingHandle.IsAllocated) settingHandle.Free();
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo resolved = null;
            bool ambiguous = false;

            foreach (CodeInstruction code in codes)
            {
                if (!(code.operand is MethodInfo method) || !IsCompatibleSetConfigValue(method))
                    continue;

                if (resolved == null)
                    resolved = method;
                else if (resolved != method)
                    ambiguous = true;
            }

            _setConfigValue = ambiguous ? null : resolved;
            if (_setConfigValue == null)
                Plugin.Log?.LogWarning("Steam transport policy disabled: RegisterGlobalCallbacks has no unique SetConfigValue target.");

            return codes;
        }

        private static bool IsCompatibleSetConfigValue(MethodInfo method)
        {
            if (method == null || method.Name != "SetConfigValue" || !method.IsStatic || method.ReturnType != typeof(bool))
                return false;

            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length != 5 ||
                !parameters[0].ParameterType.IsEnum ||
                !parameters[1].ParameterType.IsEnum ||
                parameters[2].ParameterType != typeof(IntPtr) ||
                !parameters[3].ParameterType.IsEnum ||
                parameters[4].ParameterType != typeof(IntPtr))
                return false;

            try
            {
                Enum.Parse(parameters[0].ParameterType, "k_ESteamNetworkingConfig_SendBufferSize");
                Enum.Parse(parameters[0].ParameterType, "k_ESteamNetworkingConfig_SendRateMin");
                Enum.Parse(parameters[0].ParameterType, "k_ESteamNetworkingConfig_SendRateMax");
                Enum.Parse(parameters[1].ParameterType, "k_ESteamNetworkingConfig_Global");
                Enum.Parse(parameters[3].ParameterType, "k_ESteamNetworkingConfig_Int32");
                return true;
            }
            catch
            {
                return false;
            }
        }

        [HarmonyPrepare]
        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static MethodBase TargetMethod()
        {
            Type socket = ReflectionCache.ZSteamSocketType ?? AccessTools.TypeByName("ZSteamSocket");
            return socket == null ? null : AccessTools.Method(socket, "RegisterGlobalCallbacks", Type.EmptyTypes);
        }

        private static void Postfix()
        {
            if (_setConfigValue == null) return;
            if (ApplyCurrentPolicy())
            {
                Interlocked.Exchange(ref _policyUpdateRequested, 0);
                _policyUpdateAttemptsRemaining = 0;
                return;
            }

            RequestPolicyUpdate();
        }

        private static int CurrentSendRateBytes
        {
            get { return ModConfig.Enabled.Value ? FixedSteamSendRateBytes : VanillaSteamSendRateBytes; }
        }

        private static int CurrentSendBufferBytes
        {
            get { return ModConfig.Enabled.Value ? FixedSteamSendBufferBytes : VanillaSteamSendBufferBytes; }
        }
    }
}
