using System;
using System.Collections;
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

    private static void ReviewedReceiveMods(MethodInfo receive, string craftPath, string portalPath, string creaturePath)
    {
        Type chest = Assembly.LoadFrom(craftPath).GetType("CraftFrom.ChestAuthority", true);
        Assembly portals = Assembly.LoadFrom(portalPath);
        Type transport = portals.GetType("PortalRules.PublicPortalInteraction+BindPortalCreationToTransportPatch", true);
        receivingDepth = chest.GetField("receivingData", F);
        portalContext = portals.GetType("PortalRules.PublicPortalCatalog", true).GetField("_activePortalSync", F);
        var craft = new Harmony("sighsorry.CraftFrom");
        var portalRules = new Harmony("sighsorry.PortalRules");
        var observe = new Harmony("received-save-dirty.tests.context");
        var other = new Harmony("unrelated-author.depth-probe");
        var begin = new HarmonyMethod(chest.GetMethod("BeginReplication", F));
        var end = new HarmonyMethod(chest.GetMethod("EndReplication", F));
        // Unity's null comparison treats unbacked components as destroyed. Supply storage
        // for the fixture's instance ID (the host registers the ID offset as zero).
        IntPtr identity = System.Runtime.InteropServices.Marshal.AllocHGlobal(sizeof(int));
        System.Runtime.InteropServices.Marshal.WriteInt32(identity, 1);
        FieldInfo cachedPtr = typeof(UnityEngine.Object).GetField("m_CachedPtr", F);
        try
        {
            other.Patch(receive, prefix: begin, finalizer: end);
            Check((bool)Invoke(feature, "CanMark"), "A reviewed depth scope is accepted under an unrelated owner");
            other.Patch(chest.GetMethod("EndReplication", F), prefix: new HarmonyMethod(typeof(Checks), nameof(Noop)));
            Check(!(bool)Invoke(feature, "CanMark"), "A detour of the depth cleanup itself suspends marking");
            other.UnpatchSelf();
            craft.Patch(receive, prefix: begin);
            Check(!(bool)Invoke(feature, "CanMark"), "CraftFrom prefix alone suspends marking");
            craft.Patch(receive, finalizer: end);
            Check((bool)Invoke(feature, "CanMark"), "Completing the real CraftFrom pair resumes marking");
            craft.Unpatch(receive, chest.GetMethod("EndReplication", F));
            other.Patch(receive, finalizer: end);
            Check(!(bool)Invoke(feature, "CanMark"), "Counter halves from different owners cannot form a complete scope");
            other.UnpatchSelf();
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
            observe.UnpatchSelf();
            if (creaturePath != null) ReviewedReaderMods(craft, chest, Assembly.LoadFrom(creaturePath));
            craft.Patch(receive, finalizer: end);
            Check(!(bool)Invoke(feature, "CanMark"), "Duplicate real finalizer blocks marking");
        }
        finally
        {
            cachedPtr.SetValue(ZNet.instance, IntPtr.Zero);
            System.Runtime.InteropServices.Marshal.FreeHGlobal(identity);
            portalContext.SetValue(null, null);
            other.UnpatchSelf();
            observe.UnpatchSelf();
            craft.UnpatchSelf();
            portalRules.UnpatchSelf();
        }
    }

    private static void ReviewedReaderMods(Harmony craft, Type chest, Assembly creatures)
    {
        MethodInfo deserialize = typeof(ZDO).GetMethod("Deserialize", F);
        Type observer = creatures.GetType("CreatureManager.CreatureManagerReflectionZdoHealthPatch", true);
        var creature = new Harmony("sighsorry.CreatureManager");
        var before = new HarmonyMethod(observer.GetMethod("Prefix", F));
        var after = new HarmonyMethod(observer.GetMethod("Postfix", F));
        MethodInfo values = chest.GetMethod("ReceivedValues", F);
        try
        {
            creature.Patch(deserialize, prefix: before);
            Check((bool)Invoke(reader, "CanOptimize"), "Reader leaves standalone outer prefixes active");
            creature.Patch(deserialize, postfix: after);
            Check((bool)Invoke(reader, "CanOptimize"), "CreatureManager alone admits the reader after late completion");
            creature.UnpatchSelf();
            craft.Patch(deserialize, postfix: new HarmonyMethod(values));
            Check((bool)Invoke(reader, "CanOptimize"), "CraftFrom alone admits the reader");
            creature.Patch(deserialize, prefix: before, postfix: after);
            Invoke(reader, "Shutdown");
            Invoke(reader, "Install");
            Check((bool)Invoke(reader, "CanOptimize") && (bool)Invoke(feature, "CanMark"), "Both features install with actual receive and Deserialize hooks present");
            CheckObservedData(chest, creatures, false, 4);
            CheckObservedData(chest, creatures, true, 5);
        }
        finally
        {
            SetMaster(true);
            creature.UnpatchSelf();
            craft.Unpatch(deserialize, values);
        }
    }

    private static void CheckObservedData(Type chest, Assembly creatures, bool optimized, ushort revision)
    {
        SetMaster(optimized);
        Type modifiers = creatures.GetType("CreatureManager.CreatureModifierManager", true);
        var states = (IDictionary)modifiers.GetField("ServerReflectionRequestStates", F).GetValue(null);
        states.Remove(ordinary.m_uid);
        int modifier = "CreatureManager_ModifierMask64".GetStableHashCode();
        const long reflection = 1L << 16;
        ZDOExtraData.Set(ordinary.m_uid, modifier, reflection);
        ZDOExtraData.Set(ordinary.m_uid, ZDOVars.s_health, 80f);
        ZDOExtraData.Set(ordinary.m_uid, ZDOVars.s_maxHealth, 100f);

        Type attemptType = chest.GetNestedType("Attempt", F);
        object attempt = Activator.CreateInstance(attemptType, true);
        object claim = Activator.CreateInstance(chest.GetNestedType("Claim", F), true);
        Set(claim, "Target", Raw(typeof(Smelter)));
        Set(claim, "Generation", (ushort)(revision - 1));
        ((IDictionary)attemptType.GetField("Claims", F).GetValue(attempt)).Add(ordinary.m_uid, claim);
        var pending = (IDictionary)chest.GetField("Unverified", F).GetValue(null);
        var attempts = (IList)Activator.CreateInstance(pending.GetType().GetGenericArguments()[1]);
        attempts.Add(attempt);
        pending.Add(ordinary.m_uid, attempts);
        try
        {
            var body = new ZPackage();
            body.Write((ushort)0x122); // persistent, floats and longs
            body.Write(ordinary.GetPrefab());
            body.WriteNumItems(2);
            body.Write(ZDOVars.s_health); body.Write(50f);
            body.Write(ZDOVars.s_maxHealth); body.Write(100f);
            body.WriteNumItems(1); body.Write(modifier); body.Write(reflection);
            var packet = Packet(Record(ordinary, revision, 0, ownerRevision:revision, owner:111, payload:body));
            Call(manager, "RPC_ZDOData", rpc, packet);
            object health = states[ordinary.m_uid];
            object digest = chest.Assembly.GetType("CraftFrom.PayloadDigest").GetMethod("Of", F, null, new[]{typeof(ZDO)}, null)
                .Invoke(null, new object[]{ordinary});
            Check(health != null && (float)health.GetType().GetField("LastObservedHealth", F).GetValue(health) == 50f &&
                (float)health.GetType().GetField("UnclaimedDamage", F).GetValue(health) == 30f, "Reflection tracks the 80 to 50 health change, optimized=" + optimized);
            Check(digest.Equals(claim.GetType().GetField("ReceivedPayload", F).GetValue(claim)) &&
                (uint)claim.GetType().GetField("ReceivedRevision", F).GetValue(claim) == revision &&
                (ushort)claim.GetType().GetField("ReceivedGeneration", F).GetValue(claim) == revision &&
                packet.GetPos() == packet.Size(), "CraftFrom records received payload and owner generation after full consumption, optimized=" + optimized);
        }
        finally
        {
            pending.Remove(ordinary.m_uid);
            states.Remove(ordinary.m_uid);
        }
    }
}
