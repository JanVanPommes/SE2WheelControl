using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Internal;
using Keen.VRage.Physics.Constraints;
using Keen.VRage.Physics.Constraints.Data;

namespace SE2WheelControls.Game;

/// <summary>
/// Safe, verified accessors for private unmanaged data structs nested inside WheelCornerModuleComponent.
/// Every type, field name, field type, and layout is checked during Feature.Declare().
/// </summary>
internal static class WheelStructAccess
{
    public interface IPropulsionDataAccessor
    {
        bool TryRead(DEntityContext data, out float targetSpin, out float torque);
        void Write(DEntityContext data, float targetSpin, float torque);
        void Remove(DEntityContext data);
    }

    public interface ISteerControlAccessor
    {
        void SetMaxPerFrameDelta(DEntityContext data, float maxPerFrameDelta);
    }

    public interface IConstraintDataAccessor
    {
        bool TryReplaceWheelConstraint(DEntityContext data, IWheelConstraint newConstraint);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TwoFloats
    {
        public float A;
        public float B;
    }

    private sealed class PropulsionDataAccessor<T> : IPropulsionDataAccessor where T : unmanaged
    {
        private readonly bool _targetSpinFirst;

        public PropulsionDataAccessor(bool targetSpinFirst) => _targetSpinFirst = targetSpinFirst;

        public bool TryRead(DEntityContext data, out float targetSpin, out float torque)
        {
            if (!data.TryGet<T>(out var raw))
            {
                targetSpin = 0f;
                torque = 0f;
                return false;
            }
            ref TwoFloats f = ref Unsafe.As<T, TwoFloats>(ref raw);
            if (_targetSpinFirst)
            {
                targetSpin = f.A;
                torque = f.B;
            }
            else
            {
                torque = f.A;
                targetSpin = f.B;
            }
            return true;
        }

        public void Write(DEntityContext data, float targetSpin, float torque)
        {
            T raw = default;
            ref TwoFloats f = ref Unsafe.As<T, TwoFloats>(ref raw);
            if (_targetSpinFirst)
            {
                f.A = targetSpin;
                f.B = torque;
            }
            else
            {
                f.A = torque;
                f.B = targetSpin;
            }
            data.Set(raw);
        }

        public void Remove(DEntityContext data) => data.TryRemove<T>();
    }

    private sealed class SteerControlAccessor<T> : ISteerControlAccessor where T : unmanaged
    {
        private readonly bool _deltaSecond;

        public SteerControlAccessor(bool deltaSecond) => _deltaSecond = deltaSecond;

        public void SetMaxPerFrameDelta(DEntityContext data, float maxPerFrameDelta)
        {
            if (!data.Has<T>())
                return;
            ref T raw = ref data.GetWritePtr<T>();
            ref TwoFloats f = ref Unsafe.As<T, TwoFloats>(ref raw);
            if (_deltaSecond)
                f.B = maxPerFrameDelta;
            else
                f.A = maxPerFrameDelta;
        }
    }

    private sealed class ConstraintDataAccessor<T> : IConstraintDataAccessor where T : unmanaged
    {
        private readonly FieldInfo _wheelConstraintField;

        public ConstraintDataAccessor(FieldInfo wheelConstraintField) => _wheelConstraintField = wheelConstraintField;

        public bool TryReplaceWheelConstraint(DEntityContext data, IWheelConstraint newConstraint)
        {
            if (!data.TryGet<T>(out var raw))
                return false;
            object boxed = raw;
            if (_wheelConstraintField.GetValue(boxed) is not ReferenceHandle<IWheelConstraint> handle || handle.IsEmpty)
                return false;
            // ReferenceHandle<T>.Value updates the ReferenceManager slot in place (zero handle leak).
            handle.Value = newConstraint;
            return true;
        }
    }

    public static IPropulsionDataAccessor? CreatePropulsionAccessor(Type? propulsionType, out string? error)
    {
        if (propulsionType == null) { error = "PropulsionData type missing"; return null; }
        var fSpin = propulsionType.GetField("TargetSpin", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var fTorque = propulsionType.GetField("Torque", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fSpin == null || fSpin.FieldType != typeof(float) || fTorque == null || fTorque.FieldType != typeof(float))
        {
            error = "PropulsionData missing float TargetSpin/Torque";
            return null;
        }
        int size = Marshal.SizeOf(propulsionType);
        if (size != 8)
        {
            error = $"PropulsionData unexpected size {size}";
            return null;
        }
        int offSpin = Marshal.OffsetOf(propulsionType, "TargetSpin").ToInt32();
        int offTorque = Marshal.OffsetOf(propulsionType, "Torque").ToInt32();
        if (!((offSpin == 0 && offTorque == 4) || (offSpin == 4 && offTorque == 0)))
        {
            error = $"PropulsionData unexpected offsets ({offSpin}, {offTorque})";
            return null;
        }

        error = null;
        var generic = typeof(PropulsionDataAccessor<>).MakeGenericType(propulsionType);
        return (IPropulsionDataAccessor)Activator.CreateInstance(generic, new object[] { offSpin == 0 })!;
    }

    public static ISteerControlAccessor? CreateSteerControlAccessor(Type? steerControlType, out string? error)
    {
        if (steerControlType == null) { error = "SteerControl type missing"; return null; }
        var fNorm = steerControlType.GetField("SteeringNormalized", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var fDelta = steerControlType.GetField("MaxPerFrameDelta", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fNorm == null || fNorm.FieldType != typeof(float) || fDelta == null || fDelta.FieldType != typeof(float))
        {
            error = "SteerControl missing float SteeringNormalized/MaxPerFrameDelta";
            return null;
        }
        int size = Marshal.SizeOf(steerControlType);
        if (size != 8)
        {
            error = $"SteerControl unexpected size {size}";
            return null;
        }
        int offNorm = Marshal.OffsetOf(steerControlType, "SteeringNormalized").ToInt32();
        int offDelta = Marshal.OffsetOf(steerControlType, "MaxPerFrameDelta").ToInt32();
        if (!((offNorm == 0 && offDelta == 4) || (offNorm == 4 && offDelta == 0)))
        {
            error = $"SteerControl unexpected offsets ({offNorm}, {offDelta})";
            return null;
        }

        error = null;
        var generic = typeof(SteerControlAccessor<>).MakeGenericType(steerControlType);
        return (ISteerControlAccessor)Activator.CreateInstance(generic, new object[] { offDelta == 4 })!;
    }

    public static IConstraintDataAccessor? CreateConstraintDataAccessor(Type? constraintDataType, out string? error)
    {
        if (constraintDataType == null) { error = "ConstraintData type missing"; return null; }
        var fWheel = constraintDataType.GetField("WheelConstraint", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fWheel == null || fWheel.FieldType != typeof(ReferenceHandle<IWheelConstraint>))
        {
            error = "ConstraintData missing ReferenceHandle<IWheelConstraint> WheelConstraint";
            return null;
        }

        error = null;
        var generic = typeof(ConstraintDataAccessor<>).MakeGenericType(constraintDataType);
        return (IConstraintDataAccessor)Activator.CreateInstance(generic, fWheel)!;
    }
}
