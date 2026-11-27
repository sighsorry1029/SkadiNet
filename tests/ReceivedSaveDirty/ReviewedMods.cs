using System;
using System.Reflection;
using HarmonyLib;

internal static partial class Checks
{
    private static FieldInfo receivingDepth, portalContext;
    private static bool sawSender;

    private static void ObserveReceive()
    {
        object context = portalContext.GetValue(null);
        var peer = (ZNetPeer)context?.GetType().GetField("Peer", F).GetValue(context);
        sawSender = (int)receivingDepth.GetValue(null) == 1 && peer?.m_rpc == rpc;
    }

    private static void ReviewedReceiveMods(MethodInfo receive, string craftPath, string portalPath)
    {
        Type chest = Assembly.LoadFrom(craftPath).GetType("CraftFrom.ChestAuthority", true);
        Assembly portals = Assembly.LoadFrom(portalPath);
        Type transport = portals.GetType("PortalRules.PublicPortalInteraction+BindPortalCreationToTransportPatch", true);
        receivingDepth = chest.GetField("receivingData", F);
        portalContext = portals.GetType("PortalRules.PublicPortalCatalog", true).GetField("_activePortalSync", F);
        var craft = new Harmony("sighsorry.CraftFrom");
        var portalRules = new Harmony("sighsorry.PortalRules");
        var observe = new Harmony("received-save-dirty.tests.context");
        var begin = new HarmonyMethod(chest.GetMethod("BeginReplication", F));
        var end = new HarmonyMethod(chest.GetMethod("EndReplication", F));
        // Unity's null comparison treats unbacked components as destroyed. Supply storage
        // for the fixture's instance ID (the host registers the ID offset as zero).
        IntPtr identity = System.Runtime.InteropServices.Marshal.AllocHGlobal(sizeof(int));
        System.Runtime.InteropServices.Marshal.WriteInt32(identity, 1);
        FieldInfo cachedPtr = typeof(UnityEngine.Object).GetField("m_CachedPtr", F);
        try
        {
            craft.Patch(receive, prefix: begin);
            Check(!(bool)Invoke(feature, "CanMark"), "CraftFrom prefix alone suspends marking");
            craft.Patch(receive, finalizer: end);
            Check((bool)Invoke(feature, "CanMark"), "Completing the real CraftFrom pair resumes marking");
            craft.UnpatchSelf();
            portalRules.CreateClassProcessor(transport).Patch();
            Check((bool)Invoke(feature, "CanMark"), "PortalRules alone coexists with the installed marker");
            craft.Patch(receive, prefix: begin, finalizer: end);
            Invoke(feature, "Shutdown");
            Invoke(feature, "Install");
            Check((bool)Invoke(feature, "CanMark"), "Both previously registered real receive pairs admit installation");

            // Probe inside the original receive body, without adding a wrapper to RPC_ZDOData.
            observe.Patch(typeof(ZDO).GetMethod("Deserialize", F), prefix: new HarmonyMethod(typeof(Checks), nameof(ObserveReceive)));
            Setup();
            cachedPtr.SetValue(ZNet.instance, identity);
            object previous = Activator.CreateInstance(portalContext.FieldType, new object[]{null});
            portalContext.SetValue(null, previous);
            Receive(ordinary, 2, 20);
            Check(sawSender && HasCandidate(ordinary) && ordinary.GetInt(99) == 20, "Peer and receive depth observed during an accepted persistent update");
            Check((int)receivingDepth.GetValue(null) == 0 && portalContext.GetValue(null) == previous, "Both receive scopes restored after success");
            ClearDirty();
            sawSender = false;
            Check(Fails(Packet(Record(ordinary, 3, 30), Record(portal, 2, 99, truncated:true))) &&
                sawSender && dirty[0].Count > 0 && !portalDirty[0], "Earlier object is marked and failed portal receive still propagates");
            Check((int)receivingDepth.GetValue(null) == 0 && portalContext.GetValue(null) == previous, "Both receive scopes restored after failure");
            craft.Patch(receive, finalizer: end);
            Check(!(bool)Invoke(feature, "CanMark"), "Duplicate real finalizer blocks marking");
        }
        finally
        {
            cachedPtr.SetValue(ZNet.instance, IntPtr.Zero);
            System.Runtime.InteropServices.Marshal.FreeHGlobal(identity);
            portalContext.SetValue(null, null);
            observe.UnpatchSelf();
            craft.UnpatchSelf();
            portalRules.UnpatchSelf();
        }
    }
}
