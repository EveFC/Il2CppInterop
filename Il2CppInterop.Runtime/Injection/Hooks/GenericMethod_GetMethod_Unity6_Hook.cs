using System;
using System.Linq;
using System.Runtime.InteropServices;
using Disarm;
using Disarm.InternalDisassembly;
using Il2CppInterop.Common;
using Il2CppInterop.Common.XrefScans;
using Il2CppInterop.Runtime.Runtime;
using Il2CppInterop.Runtime.Startup;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Injection.Hooks
{
    // Unity 6 can inline either the three-argument overload or the const Il2CppGenericMethod& overload.
    internal unsafe class GenericMethod_GetMethod_Unity6_Hook : Hook<GenericMethod_GetMethod_Unity6_Hook.MethodDelegate>
    {
        public override string TargetMethodName => "GenericMethod::GetMethod";
        public override MethodDelegate GetDetour() => Hook;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate Il2CppMethodInfo* MethodDelegate(Il2CppMethodInfo* methodDefinition, Il2CppGenericInst* classInst, Il2CppGenericInst* methodInst);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate Il2CppMethodInfo* ReferenceDelegate(Il2CppGenericMethod* method);

        private bool _byReference;
        private ReferenceDelegate _referenceDetour = null!;
        private ReferenceDelegate _referenceOriginal = null!;

        protected override void ApplyDetour(nint methodPtr)
        {
            if (!_byReference)
            {
                base.ApplyDetour(methodPtr);
                return;
            }

            _referenceDetour = HookByReference;
            Detour.Apply(methodPtr, _referenceDetour, out _referenceOriginal);
        }

        private Il2CppMethodInfo* HookByReference(Il2CppGenericMethod* method)
        {
            if (method != null && TryInflate(method->methodDefinition, method->context.method_inst, out var inflated))
                return inflated;
            return _referenceOriginal(method);
        }

        private Il2CppMethodInfo* Hook(Il2CppMethodInfo* methodDefinition, Il2CppGenericInst* classInst, Il2CppGenericInst* methodInst)
        {
            return TryInflate(methodDefinition, methodInst, out var inflated)
                ? inflated : Original(methodDefinition, classInst, methodInst);
        }

        private static bool TryInflate(Il2CppMethodInfo* methodDefinition, Il2CppGenericInst* methodInst, out Il2CppMethodInfo* inflated)
        {
            inflated = null;
            if (methodDefinition == null || methodInst == null) return false;

            try
            {
                // Check if the dictionary even exists before trying to access it
                if (ClassInjector.InflatedMethodFromContextDictionary == null)
                    return false;

                if (ClassInjector.InflatedMethodFromContextDictionary.TryGetValue((IntPtr)methodDefinition, out var methods))
                {
                    // If the dictionary entry is malformed, skip
                    if (methods.Item1 == null || methods.Item2 == null)
                        return false;

                    // Check our cache first
                    if (methods.Item2.TryGetValue((IntPtr)methodInst, out var inflatedMethodPointer))
                    {
                        inflated = (Il2CppMethodInfo*)inflatedMethodPointer;
                        return true;
                    }

                    // Validate the GenericInst structure before reading it
                    // On Linux, memory alignment is strict. Ensure type_argc is sane.
                    if (methodInst->type_argc > 256 || methodInst->type_argv == null)
                        return false;

                    var typeArguments = new Type[methodInst->type_argc];
                    for (var i = 0; i < methodInst->type_argc; i++)
                    {
                        var il2cppType = methodInst->type_argv[i];
                        if (il2cppType == null) return false;

                        typeArguments[i] = ClassInjector.SystemTypeFromIl2CppType(il2cppType);
                    }

                    var inflatedMethod = methods.Item1.MakeGenericMethod(typeArguments);
                    Logger.Instance.LogTrace("Inflated method: {InflatedMethod}", inflatedMethod.Name);

                    // Use the specific UnityVersionHandler for Unity 6
                    var wrappedMethod = UnityVersionHandler.Wrap(methodDefinition);
                    if (wrappedMethod == null) return false;

                    inflatedMethodPointer = (IntPtr)ClassInjector.ConvertMethodInfo(
                        inflatedMethod, UnityVersionHandler.Wrap(wrappedMethod.Class));

                    // Cache the result to prevent recalculating next time
                    methods.Item2.Add((IntPtr)methodInst, inflatedMethodPointer);

                    inflated = (Il2CppMethodInfo*)inflatedMethodPointer;
                    return true;
                }
            }
            catch (Exception ex)
            {
                Logger.Instance.LogError(ex, "Unable to inflate injected generic method");
            }

            return false;
        }

        internal static nint FindArm64ReferenceCall(nint shim)
        {
            // Android Clang builds the three pointers on the stack, then passes
            // their address in x0. Local B instructions are not calls to GetMethod.
            long? definitionOffset = null;
            long? argumentOffset = null;
            foreach (var instruction in Disassembler.Disassemble((byte*)shim, 32 * 4, (ulong)shim, Disassembler.Options.IgnoreErrors))
            {
                switch (instruction.Mnemonic)
                {
                    case Arm64Mnemonic.RET or Arm64Mnemonic.BR or Arm64Mnemonic.BLR:
                        return 0;
                    case Arm64Mnemonic.STP when instruction.Op0Reg == Arm64Register.X0 && instruction.MemBase == Arm64Register.X31:
                        definitionOffset = instruction.MemOffset;
                        break;
                    case Arm64Mnemonic.ADD when instruction.Op0Reg == Arm64Register.X0 && instruction.Op1Reg == Arm64Register.X31:
                        argumentOffset = instruction.Op2Imm;
                        break;
                    case Arm64Mnemonic.BL:
                        return definitionOffset != null && definitionOffset == argumentOffset ? (nint)instruction.BranchTarget : 0;
                }
            }
            return 0;
        }

        public override IntPtr FindTargetMethod()
        {
            var getVirtualMethodAPI = InjectorHelpers.GetIl2CppExport(nameof(IL2CPP.il2cpp_object_get_virtual_method));
            if (getVirtualMethodAPI == IntPtr.Zero) return IntPtr.Zero;

            // Follow the jump into the actual function body
            var getVirtualMethod = XrefScannerLowLevel.JumpTargets(getVirtualMethodAPI).FirstOrDefault();
            if (getVirtualMethod == IntPtr.Zero) return IntPtr.Zero;

            // We are looking for the call to GetGenericVirtualMethod
            var xrefs = XrefScannerLowLevel.JumpTargets(getVirtualMethod).ToArray();
            if (xrefs.Length == 0) return IntPtr.Zero;

            // On Linux Unity 6, it's usually the LAST jump before the end of the function
            IntPtr getGenericVirtualMethod = xrefs.Last();

            if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            {
                var referenceCall = FindArm64ReferenceCall(getGenericVirtualMethod);
                _byReference = referenceCall != 0;
                if (_byReference) return referenceCall;
            }

            // Now, inside GetGenericVirtualMethod, there is a tail-call (jmp) to GenericMethod::GetMethod
            var finalXrefs = XrefScannerLowLevel.JumpTargets(getGenericVirtualMethod).ToArray();

            if (finalXrefs.Length == 0)
                return IntPtr.Zero;

            IntPtr candidate = finalXrefs.Last();

#if DEBUG
            Logger.Instance.LogDebug($"[Scanner] Found GenericMethod::GetMethod candidate: 0x{candidate:X}");
#endif

            return candidate;
        }
    }
}
