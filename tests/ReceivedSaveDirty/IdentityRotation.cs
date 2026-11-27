using System;
using System.Runtime.InteropServices;

// The 1.0.30+ ZDO static constructor asks Unity for identity.eulerAngles.
// The isolated Mono host has no engine. Reject any other quaternion at test completion.
internal static class IdentityRotation
{
    [DllImport("mono-2.0-sgen.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void mono_add_internal_call(string name, IntPtr callback);
    [StructLayout(LayoutKind.Sequential)] private struct Quaternion { internal float X, Y, Z, W; }
    [StructLayout(LayoutKind.Sequential)] private struct Angles { internal float X, Y, Z; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Euler(ref Quaternion rotation, out Angles angles);
    private static readonly Euler Callback = Convert;
    private static bool unsupported;

    internal static void Register() => mono_add_internal_call("UnityEngine.Quaternion::Internal_ToEulerRad_Injected",
        Marshal.GetFunctionPointerForDelegate(Callback));

    private static void Convert(ref Quaternion rotation, out Angles angles)
    {
        if (rotation.X != 0f || rotation.Y != 0f || rotation.Z != 0f || rotation.W != 1f) unsupported = true;
        angles = default;
    }

    internal static void Verify()
    {
        if (unsupported) throw new InvalidOperationException("Test fixture received a nonidentity quaternion.");
    }
}
