using System;
using System.Reflection;
using HarmonyLib;

namespace SkadiNet
{
    internal static class PeerLifecycle
    {
        internal static void ClearDisconnectedPeer(object peer)
        {
            long uid = 0;
            NetReflection.TryGetPeerUid(peer, out uid);

            TransportBackpressure.ClearPeer(peer);
            FeatureNegotiation.ClearPeer(peer);
            PeerQualityMeter.ClearPeer(peer);
            OwnershipManager.ClearPeer(uid);
        }
    }

    [HarmonyPatch]
    internal static class PeerLifecycleDisposePatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static MethodBase TargetMethod()
        {
            Type peer = ReflectionCache.ZNetPeerType ?? AccessTools.TypeByName("ZNetPeer");
            return peer == null ? null : AccessTools.Method(peer, "Dispose", Type.EmptyTypes);
        }

        private static void Prefix(object __instance)
        {
            if (__instance != null)
                PeerLifecycle.ClearDisconnectedPeer(__instance);
        }
    }
}
