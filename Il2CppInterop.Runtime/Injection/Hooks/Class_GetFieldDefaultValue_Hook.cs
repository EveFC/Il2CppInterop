using System;
using System.Linq;
using System.Runtime.InteropServices;
using Disarm;
using Disarm.InternalDisassembly;
using Il2CppInterop.Common;
using Il2CppInterop.Common.XrefScans;
using Il2CppInterop.Runtime.Runtime;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.Class;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.FieldInfo;
using Il2CppInterop.Runtime.Startup;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Injection.Hooks
{
    internal unsafe class Class_GetFieldDefaultValue_Hook : Hook<Class_GetFieldDefaultValue_Hook.MethodDelegate>
    {
        public override string TargetMethodName => "Class::GetDefaultFieldValue";
        public override MethodDelegate GetDetour() => Hook;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate byte* MethodDelegate(Il2CppFieldInfo* field, out Il2CppTypeStruct* type);

        private byte* Hook(Il2CppFieldInfo* field, out Il2CppTypeStruct* type)
        {
            if (EnumInjector.GetDefaultValueOverride(field, out IntPtr newDefaultPtr))
            {
                INativeFieldInfoStruct wrappedField = UnityVersionHandler.Wrap(field);
                INativeClassStruct wrappedParent = UnityVersionHandler.Wrap(wrappedField.Parent);
                INativeClassStruct wrappedElementClass = UnityVersionHandler.Wrap(wrappedParent.ElementClass);
                type = wrappedElementClass.ByValArg.TypePointer;
                return (byte*)newDefaultPtr;
            }
            return Original(field, out type);
        }

        // Android's Field::StaticGetValue can tail-call both StaticGetValueInternal
        // and Field::GetDefaultFieldValue. A linear scan to RET crosses function boundaries.
        internal static nint FindArm64LiteralGetter(nint address)
        {
            static Arm64Instruction Read(nint pc) =>
                Disassembler.Disassemble((byte*)pc, 4, (ulong)pc, Disassembler.Options.IgnoreErrors).First();

            var literal = false;
            var hasTypeOut = false;
            Arm64Instruction previous = default;
            for (var remaining = 64; address != 0 && remaining > 0; remaining--)
            {
                var instruction = Read(address);
                address += 4;
                switch (instruction.Mnemonic)
                {
                    case Arm64Mnemonic.RET or Arm64Mnemonic.BR or Arm64Mnemonic.BLR:
                        return 0;
                    case Arm64Mnemonic.B when instruction.MnemonicConditionCode == Arm64ConditionCode.NONE:
                        address = (nint)instruction.BranchTarget;
                        break;
                    case Arm64Mnemonic.TBNZ or Arm64Mnemonic.TBZ
                        when !literal && instruction.Op1Imm == 6 &&
                             previous.Mnemonic is Arm64Mnemonic.LDRB or Arm64Mnemonic.LDR &&
                             previous.MemOffset == 8 && previous.Op0Reg == instruction.Op0Reg:
                        // Il2CppType::attrs & FIELD_ATTRIBUTE_LITERAL (0x40).
                        literal = true;
                        if (instruction.Mnemonic == Arm64Mnemonic.TBNZ)
                            address = (nint)instruction.Address + (nint)instruction.Op2Imm;
                        break;
                    case Arm64Mnemonic.ADD when literal && instruction.Op0Reg == Arm64Register.X1 &&
                                               instruction.Op1Reg == Arm64Register.X31:
                        // The second argument is the address of a local Il2CppType*.
                        hasTypeOut = true;
                        break;
                    case Arm64Mnemonic.BL when literal:
                        if (!hasTypeOut) return 0;
                        var target = (nint)instruction.BranchTarget;
                        var first = Read(target);
                        // Avoid installing a detour over a one-instruction forwarding stub.
                        return first.Mnemonic == Arm64Mnemonic.B && first.MnemonicConditionCode == Arm64ConditionCode.NONE
                            ? (nint)first.BranchTarget : target;
                }
                previous = instruction;
            }
            return 0;
        }

        private static nint FindClassGetFieldDefaultValueXref(bool forceICallMethod = false)
        {
            nint classGetDefaultFieldValue = 0;
            if (forceICallMethod)
            {
                // MonoField isn't present on 2021.2.0+
                var getValueInternal = InjectorHelpers.Il2CppMscorlib.GetType("Il2CppSystem.Reflection.MonoField")
                    ?.GetMethod(nameof(Il2CppSystem.Reflection.MonoField.GetValueInternal), new[] { typeof(Il2CppSystem.Object) });
                if (getValueInternal == null) return 0;

                var monoFieldGetValueInternalThunk = InjectorHelpers.GetIl2CppMethodPointer(getValueInternal);
                if (monoFieldGetValueInternalThunk == 0) return 0;
                Logger.Instance.LogTrace("Il2CppSystem.Reflection.MonoField::thunk_GetValueInternal: 0x{MonoFieldGetValueInternalThunkAddress}", monoFieldGetValueInternalThunk.ToInt64().ToString("X2"));

                var monoFieldGetValueInternal = XrefScannerLowLevel.JumpTargets(monoFieldGetValueInternalThunk).FirstOrDefault();
                if (monoFieldGetValueInternal == 0) return 0;
                Logger.Instance.LogTrace("Il2CppSystem.Reflection.MonoField::GetValueInternal: 0x{MonoFieldGetValueInternalAddress}", monoFieldGetValueInternal.ToInt64().ToString("X2"));

                // Field::GetValueObject could be inlined with Field::GetValueObjectForThread
                var fieldGetValueObject = XrefScannerLowLevel.JumpTargets(monoFieldGetValueInternal).FirstOrDefault();
                if (fieldGetValueObject == 0) return 0;
                Logger.Instance.LogTrace("Field::GetValueObject: 0x{FieldGetValueObjectAddress}", fieldGetValueObject.ToInt64().ToString("X2"));

                var fieldGetValueObjectForThread = XrefScannerLowLevel.JumpTargets(fieldGetValueObject).LastOrDefault();
                if (fieldGetValueObjectForThread == 0) return 0;
                Logger.Instance.LogTrace("Field::GetValueObjectForThread: 0x{FieldGetValueObjectForThreadAddress}", fieldGetValueObjectForThread.ToInt64().ToString("X2"));

                classGetDefaultFieldValue = XrefScannerLowLevel.JumpTargets(fieldGetValueObjectForThread).ElementAtOrDefault(2);
            }
            else
            {
                var getStaticFieldValueAPI = InjectorHelpers.GetIl2CppExport(nameof(IL2CPP.il2cpp_field_static_get_value));
                Logger.Instance.LogTrace("il2cpp_field_static_get_value: 0x{GetStaticFieldValueApiAddress}", getStaticFieldValueAPI.ToInt64().ToString("X2"));

                if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
                {
                    var getter = FindArm64LiteralGetter(getStaticFieldValueAPI);
                    if (getter != 0) return getter;
                }

                var getStaticFieldValue = XrefScannerLowLevel.JumpTargets(getStaticFieldValueAPI).First();
                Logger.Instance.LogTrace("Field::StaticGetValue: 0x{GetStaticFieldValueAddress}", getStaticFieldValue.ToInt64().ToString("X2"));

                var getStaticFieldValueTargets = XrefScannerLowLevel.JumpTargets(getStaticFieldValue).ToList();

                // On Unity 6000.3+ Field::GetDefaultFieldValue is inlined into Field::StaticGetValue, so the code before the first
                // 'retn' is only the literal field path: Class::GetDefaultFieldValue followed by BlobReader::GetConstantValueFromBlob.
                // Treating the last target as Field::StaticGetValueInternal would hook the middle of the blob reader instead.
                var unityVersion = Il2CppInteropRuntime.Instance.UnityVersion;
                if (getStaticFieldValueTargets.Count == 2 && (unityVersion.Major > 6000 || (unityVersion.Major == 6000 && unityVersion.Minor >= 3)))
                {
                    Logger.Instance.LogTrace("Field::GetDefaultFieldValue is inlined into Field::StaticGetValue");
                    return getStaticFieldValueTargets[0];
                }

                var getStaticFieldValueInternal = getStaticFieldValueTargets[^1];
                Logger.Instance.LogTrace("Field::StaticGetValueInternal: 0x{GetStaticFieldValueInternalAddress}", getStaticFieldValueInternal.ToInt64().ToString("X2"));

                var getStaticFieldValueInternalTargets = XrefScannerLowLevel.JumpTargets(getStaticFieldValueInternal).ToArray();

                if (getStaticFieldValueInternalTargets.Length == 0) return FindClassGetFieldDefaultValueXref(true);

                classGetDefaultFieldValue = getStaticFieldValueInternalTargets.Length == 3 ? getStaticFieldValueInternalTargets.Last() : getStaticFieldValueInternalTargets.First();
            }
            return classGetDefaultFieldValue;
        }

        public override IntPtr FindTargetMethod()
        {
            var classGetDefaultFieldValue = FindClassGetFieldDefaultValueXref();
            return classGetDefaultFieldValue;
        }
    }
}
