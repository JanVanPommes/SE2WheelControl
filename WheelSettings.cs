namespace SE2WheelControls;

/// <summary>
/// Per-wheel SE1-style runtime settings stored on the server.
/// Plain data only (no game types).
/// </summary>
internal sealed class WheelConfig
{
    /// <summary>Whether this wheel responds to left/right steering input.</summary>
    public bool SteeringEnabled;

    /// <summary>Reverses this wheel's steering direction (defaults ON for rear wheels, OFF for front wheels).</summary>
    public bool InvertSteering;

    /// <summary>Propulsion power in percent [0..100].</summary>
    public float PowerPercent = 100f;

    /// <summary>
    /// Suspension height offset in meters. Negative extends the wheel downward (raises vehicle);
    /// positive retracts the wheel upward (lowers vehicle), matching Space Engineers 1.
    /// </summary>
    public float HeightOffsetMeters;

    /// <summary>Last height offset applied to the Havok wheel constraint.</summary>
    public float AppliedHeightOffsetMeters;

    /// <summary>Suspension strength in percent [0..100], synced with SE2 SuspensionStiffness.</summary>
    public float StrengthPercent = 50f;

    /// <summary>Maximum steering angle in degrees [0..60].</summary>
    public float MaxSteerAngleDeg = 20f;

    /// <summary>
    /// Propulsion override in percent [-100..100]. Non-zero drives the wheel continuously
    /// even without cockpit W/S input.
    /// </summary>
    public float PropulsionOverridePercent;

    /// <summary>Default max steering angle from the wheel definition (degrees).</summary>
    public float DefaultMaxSteerAngleDeg = 20f;

    /// <summary>Default steering enabled state (front wheels ON, rear wheels OFF).</summary>
    public bool DefaultSteeringEnabled;

    /// <summary>Default invert steering state (front wheels OFF, rear wheels ON).</summary>
    public bool DefaultInvertSteering;

    /// <summary>Max height offset magnitude (meters), derived from suspension travel length.</summary>
    public float MaxHeightOffsetMeters = 0.5f;

    /// <summary>Tracks whether PropulsionOverride was active on the previous tick so 0% clears throttle once.</summary>
    public bool WasOverrideActive;

    /// <summary>True when steering was explicitly turned off and needs a one-time zeroing.</summary>
    public bool SteeringZeroPending;

    /// <summary>True when Power changed and needs TangentialAccelerationRate synced.</summary>
    public bool PowerDirty = true;

    /// <summary>True when MaxSteerAngle changed and needs immediate re-application.</summary>
    public bool MaxSteerDirty;

    /// <summary>True when Strength changed from our UI and needs SetSuspensionStiffness.</summary>
    public bool StrengthDirty;

    /// <summary>True when HeightOffset changed and needs constraint rebuild.</summary>
    public bool HeightDirty;

    /// <summary>Cooldown ticks before next constraint rebuild while dragging Height Offset.</summary>
    public int HeightRebuildCooldown;

    /// <summary>True until we have checked the active world's saved wheel settings for this wheel.</summary>
    public bool PersistenceLookupPending = true;

    /// <summary>True once the user has explicitly modified this wheel during the current session.</summary>
    public bool UserModified;

    public void ApplySaved(SavedWheelSettings saved, float currentStiffnessPercent)
    {
        SteeringEnabled = saved.SteeringEnabled;
        InvertSteering = saved.InvertSteering;
        SteeringZeroPending = !SteeringEnabled;
        PowerPercent = Math.Clamp(saved.PowerPercent, 0f, 100f);
        PowerDirty = true;
        HeightOffsetMeters = Math.Clamp(saved.HeightOffsetMeters, -MaxHeightOffsetMeters, MaxHeightOffsetMeters);
        HeightDirty = MathF.Abs(HeightOffsetMeters - AppliedHeightOffsetMeters) > 0.002f;
        StrengthPercent = Math.Clamp(saved.StrengthPercent, 0f, 100f);
        StrengthDirty = MathF.Abs(StrengthPercent - currentStiffnessPercent) > 0.25f;
        MaxSteerAngleDeg = Math.Clamp(saved.MaxSteerAngleDeg, 0f, 60f);
        MaxSteerDirty = true;
        PropulsionOverridePercent = Math.Clamp(saved.PropulsionOverridePercent, -100f, 100f);
        PersistenceLookupPending = false;
    }

    public void ResetToDefaults()
    {
        SteeringEnabled = DefaultSteeringEnabled;
        InvertSteering = DefaultInvertSteering;
        SteeringZeroPending = !SteeringEnabled;
        PowerPercent = 100f;
        PowerDirty = true;
        HeightOffsetMeters = 0f;
        HeightDirty = MathF.Abs(AppliedHeightOffsetMeters) > 0.001f;
        MaxSteerAngleDeg = DefaultMaxSteerAngleDeg;
        MaxSteerDirty = true;
        PropulsionOverridePercent = 0f;
        PersistenceLookupPending = false;
        UserModified = true;
    }
}

internal enum WheelCommandKind
{
    SetSteering,
    SetInvertSteering,
    SetPower,
    SetHeightOffset,
    SetStrength,
    SetMaxSteerAngle,
    SetPropulsionOverride,
    ResetDefaults
}

/// <summary>
/// Immutable snapshot published by the server for the currently selected wheel(s)
/// so the Avalonia UI thread never touches server components directly.
/// </summary>
internal sealed record WheelInspectorSnapshot(
    int WheelCount,
    bool SteeringEnabled,
    bool SteeringMixed,
    int SteeringOnCount,
    bool InvertSteering,
    bool InvertSteeringMixed,
    int InvertSteeringOnCount,
    float PowerPercent,
    float HeightOffsetMeters,
    float MaxHeightOffsetMeters,
    float StrengthPercent,
    float MaxSteerAngleDeg,
    float PropulsionOverridePercent,
    long Version);
