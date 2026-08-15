using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;

namespace SkadiNet
{
    [HarmonyPatch]
    internal static class ZSteamSocketRegisterGlobalCallbacksRatePatch
    {
        private const int VanillaSteamSendRateBytes = 153600;
        private const int AutomaticSteamSendRateBytes = 0;
        private const int MaxRateUpdateAttempts = 3;
        private const double RateUpdateRetrySeconds = 1.0;
        private static int _rateUpdateRequested;
        private static int _rateUpdateAttemptsRemaining;
        private static double _nextRateUpdateTime;
        private static MethodInfo _setConfigValue;

        internal static void Initialize()
        {
            if (ModConfig.Enabled == null) return;
            Interlocked.Exchange(ref _rateUpdateRequested, 0);
            _rateUpdateAttemptsRemaining = 0;
            _nextRateUpdateTime = 0;
            ModConfig.Enabled.SettingChanged -= OnEnabledChanged;
            ModConfig.Enabled.SettingChanged += OnEnabledChanged;
        }

        internal static void Shutdown()
        {
            if (ModConfig.Enabled != null)
                ModConfig.Enabled.SettingChanged -= OnEnabledChanged;
            Interlocked.Exchange(ref _rateUpdateRequested, 0);
            _rateUpdateAttemptsRemaining = 0;
            _nextRateUpdateTime = 0;
            ApplySendRate(VanillaSteamSendRateBytes);
        }

        internal static void ApplyPendingRate()
        {
            if (Interlocked.Exchange(ref _rateUpdateRequested, 0) != 0)
            {
                _rateUpdateAttemptsRemaining = MaxRateUpdateAttempts;
                _nextRateUpdateTime = 0;
            }

            if (_rateUpdateAttemptsRemaining <= 0) return;
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            if (now < _nextRateUpdateTime) return;

            if (ApplySendRate(CurrentSendRateBytes))
            {
                _rateUpdateAttemptsRemaining = 0;
                return;
            }

            _rateUpdateAttemptsRemaining--;
            if (_rateUpdateAttemptsRemaining > 0)
                _nextRateUpdateTime = now + RateUpdateRetrySeconds;
        }

        private static void OnEnabledChanged(object sender, EventArgs args)
        {
            Interlocked.Exchange(ref _rateUpdateRequested, 1);
        }

        private static bool ApplySendRate(int rate)
        {
            GCHandle rateHandle = default;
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
                object globalScope = Enum.Parse(scopeType, "k_ESteamNetworkingConfig_Global");
                object int32Type = Enum.Parse(dataType, "k_ESteamNetworkingConfig_Int32");

                rateHandle = GCHandle.Alloc(rate, GCHandleType.Pinned);
                object[] args = { sendRateMin, globalScope, IntPtr.Zero, int32Type, rateHandle.AddrOfPinnedObject() };
                bool minUpdated = setConfigValue.Invoke(null, args) is bool minResult && minResult;
                args[0] = sendRateMax;
                bool maxUpdated = setConfigValue.Invoke(null, args) is bool maxResult && maxResult;
                return minUpdated && maxUpdated;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (rateHandle.IsAllocated) rateHandle.Free();
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo resolved = null;
            bool ambiguous = false;

            foreach (CodeInstruction code in codes)
            {
                if (!(code.operand is MethodInfo method) ||
                    method.Name != "SetConfigValue" ||
                    method.GetParameters().Length != 5)
                    continue;

                if (resolved == null)
                    resolved = method;
                else if (resolved != method)
                    ambiguous = true;
            }

            _setConfigValue = ambiguous ? null : resolved;
            if (_setConfigValue == null)
                Plugin.Log?.LogWarning("Steam send-rate policy disabled: RegisterGlobalCallbacks has no unique SetConfigValue target.");

            return codes;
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
            Interlocked.Exchange(ref _rateUpdateRequested, 1);
        }

        private static int CurrentSendRateBytes
        {
            get { return ModConfig.Enabled.Value ? AutomaticSteamSendRateBytes : VanillaSteamSendRateBytes; }
        }
    }
}
