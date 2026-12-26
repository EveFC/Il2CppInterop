using System;
using System.Linq;
using System.Runtime.InteropServices;
using Il2CppInterop.Common.XrefScans;

namespace Il2CppInterop.Runtime.XrefScans;

internal class XrefScanImpl : IXrefScannerImpl
{
    public unsafe (XrefScanUtil.InitMetadataForMethod, IntPtr)? GetMetadataResolver()
    {
        IntPtr nativeMethodInfo;
        try
        {
            // Resolve UnityEngine.Object's static constructor directly in the IL2CPP domain.
            var image = IL2CPP.GetIl2CppImage("UnityEngine.CoreModule.dll");
            if (image == IntPtr.Zero) return null;

            var unityObject = IL2CPP.il2cpp_class_from_name(image, "UnityEngine", "Object");
            if (unityObject == IntPtr.Zero) return null;

            nativeMethodInfo = IL2CPP.il2cpp_class_get_method_from_name(unityObject, ".cctor", 0);
            if (nativeMethodInfo == IntPtr.Zero) return null;
        }
        catch (Exception ex) when (ex.GetBaseException() is DllNotFoundException or EntryPointNotFoundException)
        {
            // IL2CPP's type initializer can wrap a missing library or export. Scanning can continue without metadata.
            return null;
        }

        var codeStart = *(IntPtr*)nativeMethodInfo;
        if (codeStart == IntPtr.Zero) return null;

        var target = XrefScannerLowLevel.JumpTargets(codeStart).FirstOrDefault();
        if (target == IntPtr.Zero) return null;

        return (Marshal.GetDelegateForFunctionPointer<XrefScanUtil.InitMetadataForMethod>(target), target);
    }

    public bool XrefGlobalClassFilter(IntPtr movTarget)
    {
        var valueAtMov = (IntPtr)Marshal.ReadInt64(movTarget);
        if (valueAtMov != IntPtr.Zero)
        {
            var targetClass = (IntPtr)Marshal.ReadInt64(valueAtMov);
            return targetClass == Il2CppClassPointerStore<string>.NativeClassPtr ||
                   targetClass == Il2CppClassPointerStore<Type>.NativeClassPtr;
        }

        return false;
    }
}
