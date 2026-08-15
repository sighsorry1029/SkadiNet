using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace SkadiNet
{
    internal struct MemoryPressureSnapshot
    {
        public bool Known;
        public ulong TotalMB;
        public ulong AvailableMB;
        public int LoadPercent;
    }

    internal static class ClientStutterGuard
    {
        private static Plugin _plugin;
        private static Coroutine _cleanupCoroutine;
        private static volatile int _mainThreadId;
        private static double _criticalUntil;
        private static bool _pendingGc;
        private static double _firstPendingSince;
        private static bool _runningCleanup;

        internal static void Initialize(Plugin plugin)
        {
            _plugin = plugin;
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            _criticalUntil = 0;
            _pendingGc = false;
            _firstPendingSince = 0;
            _runningCleanup = false;

            EnsureCleanupScheduler();
        }

        internal static void Shutdown()
        {
            RunPendingCleanup();
            try
            {
                if (_cleanupCoroutine != null && _plugin != null)
                    _plugin.StopCoroutine(_cleanupCoroutine);
            }
            catch { }
            _cleanupCoroutine = null;
            _plugin = null;
            _mainThreadId = 0;
            _criticalUntil = 0;
        }

        internal static bool IsActive
        {
            get
            {
                if (!EffectiveConfig.ClientStutterGuardEnabled)
                    return false;
                if (IsDedicatedLike())
                    return false;
                return true;
            }
        }

        private static bool IsDedicatedLike()
        {
            try { if (NetReflection.IsDedicatedServer()) return true; } catch { }
            try
            {
                if (Application.isBatchMode) return true;
                if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return true;
            }
            catch { }
            return false;
        }

        private static void ExtendCriticalWindow(float seconds)
        {
            if (!IsActive || seconds <= 0f) return;

            double until = Time.realtimeSinceStartupAsDouble + seconds;
            if (until > _criticalUntil)
                _criticalUntil = until;
        }

        internal static void MarkInitialSyncWindow()
        {
            ExtendCriticalWindow(Math.Max(0.1f, EffectiveConfig.ClientStutterInitialSyncWindowSeconds));
        }

        internal static void MarkTeleportWindow()
        {
            ExtendCriticalWindow(Math.Max(0.1f, EffectiveConfig.ClientStutterTeleportWindowSeconds));
        }

        internal static void MarkFullSnapshotBurstWindow()
        {
            ExtendCriticalWindow(Math.Max(0.1f, EffectiveConfig.ClientStutterFullSnapshotWindowSeconds));
        }

        internal static void MarkCombatWindow()
        {
            ExtendCriticalWindow(Math.Max(0.1f, EffectiveConfig.ClientStutterCombatWindowSeconds));
        }

        internal static void MarkShipTravelWindow()
        {
            ExtendCriticalWindow(Math.Max(0.1f, EffectiveConfig.ClientStutterShipWindowSeconds));
        }

        internal static bool TryHandleGcCollect()
        {
            if (Thread.CurrentThread.ManagedThreadId != _mainThreadId) return true;
            if (_runningCleanup) return true;
            if (!IsActive)
            {
                ClearPendingCleanup();
                return true;
            }

            if (ShouldDelayCleanup())
            {
                RequestPending();
                return false;
            }

            ClearPendingCleanup();
            return true;
        }

        private static void RequestPending()
        {
            _pendingGc = true;
            if (_firstPendingSince <= 0) _firstPendingSince = Time.realtimeSinceStartupAsDouble;

            EnsureCleanupScheduler();
        }

        private static void EnsureCleanupScheduler()
        {
            if (_cleanupCoroutine != null) return;
            if (_plugin == null) return;
            if (!IsActive) return;
            _cleanupCoroutine = _plugin.StartCoroutine(CleanupScheduler());
        }

        private static IEnumerator CleanupScheduler()
        {
            while (true)
            {
                float wait = Math.Max(0.25f, EffectiveConfig.ClientStutterIdleCleanupPollSeconds);
                yield return new WaitForSecondsRealtime(wait);
                TryRunPendingCleanup();
            }
        }

        private static bool TryRunPendingCleanup()
        {
            if (!_pendingGc) return false;
            if (_runningCleanup) return false;

            if (ShouldDelayCleanup())
                return false;

            return RunPendingCleanup();
        }

        private static bool RunPendingCleanup()
        {
            if (!_pendingGc || _runningCleanup) return false;

            ClearPendingCleanup();
            _runningCleanup = true;
            try
            {
                GC.Collect();
            }
            finally
            {
                _runningCleanup = false;
            }
            return true;
        }

        private static void ClearPendingCleanup()
        {
            _pendingGc = false;
            _firstPendingSince = 0;
        }

        private static bool ShouldDelayCleanup()
        {
            if (!IsActive) return false;

            bool maxDelayExceeded = _firstPendingSince > 0 && Time.realtimeSinceStartupAsDouble - _firstPendingSince >= Math.Max(1f, EffectiveConfig.ClientStutterMaxDelaySeconds);
            if (maxDelayExceeded) return false;

            if (_criticalUntil > Time.realtimeSinceStartupAsDouble)
            {
                return !IsMemoryPressure();
            }

            return IsMemoryPlentiful();
        }

        private static bool IsMemoryPlentiful()
        {
            MemoryPressureSnapshot snapshot = GetMemorySnapshot();
            if (!snapshot.Known) return false;
            return snapshot.LoadPercent < Math.Max(1, EffectiveConfig.ClientStutterMemoryPressureThresholdPercent) &&
                   snapshot.AvailableMB >= (ulong)Math.Max(0, EffectiveConfig.ClientStutterMinimumFreeMemoryMB);
        }

        private static bool IsMemoryPressure()
        {
            MemoryPressureSnapshot snapshot = GetMemorySnapshot();
            if (!snapshot.Known) return false;
            return snapshot.LoadPercent >= Math.Max(1, EffectiveConfig.ClientStutterMemoryPressureThresholdPercent) ||
                   snapshot.AvailableMB < (ulong)Math.Max(0, EffectiveConfig.ClientStutterMinimumFreeMemoryMB);
        }

        private static MemoryPressureSnapshot GetMemorySnapshot()
        {
            if (TryGetWindowsMemory(out MemoryPressureSnapshot windows)) return windows;
            if (TryGetProcMemInfo(out MemoryPressureSnapshot linux)) return linux;
            return new MemoryPressureSnapshot { Known = false };
        }

        private static bool TryGetWindowsMemory(out MemoryPressureSnapshot snapshot)
        {
            snapshot = new MemoryPressureSnapshot();
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return false;
            try
            {
                MEMORYSTATUSEX status = new MEMORYSTATUSEX();
                status.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                if (!GlobalMemoryStatusEx(ref status)) return false;
                snapshot.Known = true;
                snapshot.TotalMB = status.ullTotalPhys / 1024UL / 1024UL;
                snapshot.AvailableMB = status.ullAvailPhys / 1024UL / 1024UL;
                snapshot.LoadPercent = (int)status.dwMemoryLoad;
                return snapshot.TotalMB > 0;
            }
            catch { return false; }
        }

        private static bool TryGetProcMemInfo(out MemoryPressureSnapshot snapshot)
        {
            snapshot = new MemoryPressureSnapshot();
            try
            {
                const string path = "/proc/meminfo";
                if (!File.Exists(path)) return false;
                ulong totalKb = 0;
                ulong availableKb = 0;
                foreach (string line in File.ReadAllLines(path))
                {
                    if (line.StartsWith("MemTotal:", StringComparison.Ordinal)) totalKb = ParseKb(line);
                    else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal)) availableKb = ParseKb(line);
                }
                if (totalKb == 0 || availableKb == 0) return false;
                snapshot.Known = true;
                snapshot.TotalMB = totalKb / 1024UL;
                snapshot.AvailableMB = availableKb / 1024UL;
                snapshot.LoadPercent = (int)Math.Round(100.0 * (1.0 - (double)availableKb / totalKb));
                return true;
            }
            catch { return false; }
        }

        private static ulong ParseKb(string line)
        {
            string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 1; i < parts.Length; ++i)
            {
                if (ulong.TryParse(parts[i], out ulong kb)) return kb;
            }
            return 0;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
    }

    [HarmonyPatch]
    internal static class ClientStutterGuardGcCollectPatch
    {
        private static MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(GC), nameof(GC.Collect), Type.EmptyTypes);
        }

        private static bool Prefix()
        {
            return ClientStutterGuard.TryHandleGcCollect();
        }
    }

    [HarmonyPatch]
    internal static class ClientStutterGuardTerminalGcCollectPatch
    {
        private static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                typeof(GC),
                nameof(GC.Collect),
                new[] { typeof(int), typeof(GCCollectionMode), typeof(bool), typeof(bool) });
        }

        private static bool Prefix(int generation, GCCollectionMode mode)
        {
            // Preserve the runtime's argument validation and its exceptions.
            if (generation < 0 || !Enum.IsDefined(typeof(GCCollectionMode), mode))
                return true;
            return ClientStutterGuard.TryHandleGcCollect();
        }
    }

    [HarmonyPatch]
    internal static class ClientStutterGuardZNetConnectionPatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static MethodBase TargetMethod()
        {
            Type znet = ReflectionCache.ZNetType ?? AccessTools.TypeByName("ZNet");
            Type peer = ReflectionCache.ZNetPeerType ?? AccessTools.TypeByName("ZNetPeer");
            return znet == null || peer == null
                ? null
                : AccessTools.Method(znet, "OnNewConnection", new[] { peer });
        }

        private static void Postfix()
        {
            ClientStutterGuard.MarkInitialSyncWindow();
        }
    }

    [HarmonyPatch]
    internal static class ClientStutterGuardZdoDataPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            Type zdoMan = ReflectionCache.ZDOManType ?? AccessTools.TypeByName("ZDOMan");
            if (zdoMan == null) yield break;

            foreach (MethodInfo method in zdoMan.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (method.Name == "RPC_ZDOData")
                    yield return method;
            }
        }

        private static void Prefix(object[] __args)
        {
            try
            {
                if (NetReflection.IsServer()) return;
                // Do not extend the window for every tiny incremental ZDOData packet.
                // The guard is aimed at initial/full-sync bursts.
                if (__args == null || ReflectionCache.ZPackageType == null) return;

                foreach (object arg in __args)
                {
                    if (arg == null || !ReflectionCache.ZPackageType.IsInstanceOfType(arg)) continue;
                    if (ZPackageTools.Size(arg) >= 32 * 1024)
                    {
                        ClientStutterGuard.MarkFullSnapshotBurstWindow();
                        return;
                    }
                }
            }
            catch { }
        }
    }

    [HarmonyPatch]
    internal static class ClientStutterGuardLoadingScreenPatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static MethodBase TargetMethod()
        {
            Type scene = AccessTools.TypeByName("ZNetScene");
            return scene == null ? null : AccessTools.Method(scene, "InLoadingScreen", Type.EmptyTypes);
        }

        private static void Postfix(bool __result)
        {
            if (__result) ClientStutterGuard.MarkTeleportWindow();
        }
    }

    [HarmonyPatch]
    internal static class ClientStutterGuardShipTravelPatch
    {
        private static FieldInfo _bodyField;

        [HarmonyPrepare]
        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static MethodBase TargetMethod()
        {
            Type ship = AccessTools.TypeByName("Ship");
            if (ship == null) return null;
            _bodyField = ReflectionCache.SilentField(ship, "m_body");
            return AccessTools.Method(ship, "CustomFixedUpdate") ?? AccessTools.Method(ship, "FixedUpdate");
        }

        private static void Postfix(object __instance)
        {
            if (__instance == null) return;
            try
            {
                Rigidbody body = _bodyField?.GetValue(__instance) as Rigidbody;
                if (body != null && body.linearVelocity.sqrMagnitude > 4f)
                    ClientStutterGuard.MarkShipTravelWindow();
            }
            catch { }
        }
    }
}
