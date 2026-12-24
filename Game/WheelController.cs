using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Keen.Game2.Simulation.GameSystems.GridId;
using Keen.Game2.Simulation.RuntimeSystems.Saves;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.GameSystems.GameTimes;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Multiplayer.SecureIds;
using Keen.VRage.Physics;
using Keen.VRage.Physics.Constraints;
using Keen.VRage.Physics.Constraints.Arguments;
using Keen.VRage.Physics.Constraints.Data;
using SE2Core;

namespace SE2WheelControls.Game;

internal readonly record struct ServerWheelCommand(
    EntityId[] TargetEntityIds,
    WheelCommandKind Kind,
    float FloatValue,
    bool BoolValue);

/// <summary>
/// Server-side controller for SE1-style wheel settings.
/// Owns per-wheel runtime configs, executes UI commands on the server DCS thread,
/// rebuilds Havok constraints for Height Offset, persists settings per world &amp; grid,
/// and publishes immutable UI snapshots.
/// </summary>
internal static class WheelController
{
    private static readonly ConditionalWeakTable<WheelCornerModuleComponent, WheelConfig> Configs = new();
    private static readonly object TrackedLock = new();
    private static readonly List<WeakReference<WheelCornerModuleComponent>> TrackedWheels = new();
    private static readonly HashSet<WheelCornerModuleComponent> TrackedSet = new(ReferenceEqualityComparer.Instance);

    private static readonly ConcurrentQueue<ServerWheelCommand> CommandQueue = new();
    private static readonly ConcurrentQueue<(WeakReference<WheelCornerModuleComponent> Wheel, int Retries)> PendingRestores = new();
    private static readonly WheelPersistenceStore Persistence = new();

    private static readonly object WatchLock = new();
    private static EntityId[] _watchedEntityIds = Array.Empty<EntityId>();
    private static EntityId? _bvWatchedId;
    private static readonly ConcurrentDictionary<EntityId, WheelInspectorSnapshot> SingleSnapshots = new();
    private static WeakReference<Session>? _lastServerSession;
    private static bool _initialWorldScanDone;
    private static volatile bool _snapshotDirty;
    private static volatile WheelInspectorSnapshot? _latestSnapshot;
    private static long _snapshotVersion;
    private static int _tickCounter;

    // One-time diagnostic flags (logged on first fire via Interlocked).
    private static int _loggedCollect;
    private static int _loggedSteer;
    private static int _loggedPropulsion;
    private static int _loggedServerTick;

    // Reflected private members resolved by Hooks.Declare().
    internal static FieldInfo? ConstraintField;
    internal static FieldInfo? SuspensionField;
    internal static FieldInfo? PhysicsField;
    internal static FieldInfo? PropulsionMotorField;
    internal static FieldInfo? GameTimeField;

    internal static Action<WheelCornerModuleComponent, float>? SetSteeringControl;
    internal static Action<WheelCornerModuleComponent, float>? SetThrottleControl;
    internal static Action<WheelCornerModuleComponent, float>? SetBrakingControl;
    internal static Func<WheelCornerModuleComponent, Entity, RelativeTransform>? GetWheelPivot;
    internal static Func<CubeGridComponent, Vector3>? GetWheelsPivot;

    internal static WheelStructAccess.IPropulsionDataAccessor? PropulsionAccessor;
    internal static WheelStructAccess.ISteerControlAccessor? SteerControlAccessor;
    internal static WheelStructAccess.IConstraintDataAccessor? ConstraintDataAccessor;

    public static WheelInspectorSnapshot? LatestSnapshot => _latestSnapshot;

    public static void SetWatchedEntities(EntityId[] entityIds)
    {
        lock (WatchLock)
        {
            _watchedEntityIds = entityIds;
            if (entityIds.Length == 0)
                _latestSnapshot = null;
            _snapshotDirty = true;
        }
    }

    public static void WatchBuildVisionEntity(EntityId entityId)
    {
        lock (WatchLock)
        {
            _bvWatchedId = entityId;
            _snapshotDirty = true;
        }
    }

    public static void ClearBuildVisionWatch()
    {
        lock (WatchLock)
            _bvWatchedId = null;
    }

    public static bool TryGetSingleSnapshot(EntityId entityId, out WheelInspectorSnapshot? snapshot)
    {
        return SingleSnapshots.TryGetValue(entityId, out snapshot);
    }

    public static void EnqueueCommand(ServerWheelCommand command)
    {
        CommandQueue.Enqueue(command);
    }

    /// <summary>Called at 1 Hz from the engine thread to flush debounced persistence writes or unload on menu return.</summary>
    public static void TickPersistence(bool hasServerSession)
    {
        if (!hasServerSession)
        {
            if (Persistence.HasActiveWorld)
                Persistence.UnloadWorld();
            return;
        }

        Persistence.FlushIfDue();
    }

    public static void Shutdown()
    {
        ClearBuildVisionWatch();
        Persistence.UnloadWorld();
    }

    public static void Declare(Feature f)
    {
        Type wt = typeof(WheelCornerModuleComponent);

        ConstraintField = f.NeedField(wt, "_constraint");
        SuspensionField = f.NeedField(wt, "_suspension");
        PhysicsField = f.NeedField(wt, "_physics");
        PropulsionMotorField = f.NeedField(wt, "_propulsionMotor");
        GameTimeField = f.NeedField(wt, "_gameTime");

        var mSteer = f.NeedMethod(wt, "SetSteeringControl", new[] { typeof(float) });
        var mThrottle = f.NeedMethod(wt, "SetThrottleControl", new[] { typeof(float) });
        var mBrake = f.NeedMethod(wt, "SetBrakingControl", new[] { typeof(float) });
        var mPivot = f.NeedMethod(wt, "GetWheelPivot", new[] { typeof(Entity) });
        var mGridPivot = f.NeedMethod(wt, "GetWheelsPivot", new[] { typeof(CubeGridComponent) });

        if (mSteer is MethodInfo miSteer)
            SetSteeringControl = miSteer.CreateDelegate<Action<WheelCornerModuleComponent, float>>();
        if (mThrottle is MethodInfo miThrottle)
            SetThrottleControl = miThrottle.CreateDelegate<Action<WheelCornerModuleComponent, float>>();
        if (mBrake is MethodInfo miBrake)
            SetBrakingControl = miBrake.CreateDelegate<Action<WheelCornerModuleComponent, float>>();
        if (mPivot is MethodInfo miPivot)
            GetWheelPivot = miPivot.CreateDelegate<Func<WheelCornerModuleComponent, Entity, RelativeTransform>>();
        if (mGridPivot is MethodInfo miGridPivot)
            GetWheelsPivot = miGridPivot.CreateDelegate<Func<CubeGridComponent, Vector3>>();

        Type? propType = wt.GetNestedType("PropulsionData", BindingFlags.NonPublic | BindingFlags.Public);
        Type? steerCtrlType = wt.GetNestedType("SteerControl", BindingFlags.NonPublic | BindingFlags.Public);
        Type? constraintDataType = wt.GetNestedType("ConstraintData", BindingFlags.NonPublic | BindingFlags.Public);

        f.Need("WheelCornerModuleComponent.PropulsionData layout", () =>
        {
            PropulsionAccessor = WheelStructAccess.CreatePropulsionAccessor(propType, out var err);
            if (err != null) Log.Write($"PropulsionData check failed: {err}");
            return PropulsionAccessor != null;
        });

        f.Need("WheelCornerModuleComponent.SteerControl layout", () =>
        {
            SteerControlAccessor = WheelStructAccess.CreateSteerControlAccessor(steerCtrlType, out var err);
            if (err != null) Log.Write($"SteerControl check failed: {err}");
            return SteerControlAccessor != null;
        });

        f.Need("WheelCornerModuleComponent.ConstraintData layout", () =>
        {
            ConstraintDataAccessor = WheelStructAccess.CreateConstraintDataAccessor(constraintDataType, out var err);
            if (err != null) Log.Write($"ConstraintData check failed: {err}");
            return ConstraintDataAccessor != null;
        });

        f.Postfix(wt, "CollectInput", typeof(WheelController), nameof(CollectInputPostfix));
        f.Postfix(wt, "ApplySteeringToPhysics", typeof(WheelController), nameof(ApplySteeringPostfix));
        f.Postfix(wt, "UpdatePropulsionController", typeof(WheelController), nameof(UpdatePropulsionControllerPostfix));
        f.Postfix(wt, "CreateConstraint", typeof(WheelController), nameof(CreateConstraintPostfix));
        // Hook the in-process server tick directly instead of Scene.Tick(bool) so we never run at startup/menu
        // and never collide with other plugins or SE2PluginLoader patching Scene.Tick.
        f.Prefix("Keen.Game2.InProcessServerWorldTickComponent", "TickServerInternal", typeof(WheelController), nameof(ServerTickPrefix));
    }

    // -------------------------------------------------------------------------
    // Harmony hooks
    // -------------------------------------------------------------------------

    private static void CollectInputPostfix(
        ControlData controlData,
        ControlReferenceOrientation controlOrientation,
        CubeGridComponent grid)
    {
        if (Interlocked.Exchange(ref _loggedCollect, 1) == 0)
            Log.Write("CollectInput hook active.");

        if (grid == null || SetSteeringControl == null || SetThrottleControl == null || SetBrakingControl == null || GetWheelsPivot == null)
            return;

        ReadOnlySpan<WheelCornerModuleComponent> wheels = WheelCornerModuleComponent.GetCornerModulesOnGrid(grid.Data);
        if (wheels.Length == 0)
            return;

        Quaternion refOrient = controlOrientation.Orientation;
        Vector3 wheelsPivot = GetWheelsPivot(grid);
        Vector3 movementLocal = Vector3.Transform(controlData.Movement, Quaternion.Conjugate(refOrient));

        for (int i = 0; i < wheels.Length; i++)
        {
            WheelCornerModuleComponent wheel = wheels[i];
            WheelConfig cfg = GetOrCreateConfig(wheel, refOrient, wheelsPivot);

            // 1. Steering ON/OFF + Invert Steering (rear wheels default to InvertSteering = true).
            if (!cfg.SteeringEnabled)
            {
                SetSteeringControl(wheel, 0f);
            }
            else
            {
                Quaternion wheelRelOrient = Quaternion.Conjugate(refOrient) * wheel.Data.GetRelativeTransform().Orientation;
                float steerRaw = Vector3.Up.Dot(wheelRelOrient.GetUp()) * Vector3.Left.Dot(movementLocal);
                if (MathF.Abs(steerRaw) < 0.01f)
                    steerRaw = 0f;
                float steerSign = cfg.InvertSteering ? -1f : 1f;
                SetSteeringControl(wheel, Math.Clamp(steerRaw * steerSign, -1f, 1f));
            }

            // 2. Propulsion Override takes precedence over cockpit W/S input (unless parked or 0% power).
            if (cfg.PowerPercent > 0.1f && MathF.Abs(cfg.PropulsionOverridePercent) > 0.05f && !wheel.IsParked)
            {
                float throttle = ComputeOverrideThrottle(wheel, refOrient, cfg.PropulsionOverridePercent / 100f);
                SetThrottleControl(wheel, throttle);
                SetBrakingControl(wheel, 0f);
            }
            // 3. Zero ThrottleControl when Power = 0% (excludes coasting axles from ComputeSlowestPeerThrottleSpin)
            //    OR when |movementLocal.Z| < 0.01 (fixes vanilla SE2's floating-point bug on 90°-rotated grids where
            //    pure A/D input leaves ~1e-7 noise on Z and MathF.Sign(throttle) engages full forward/reverse motor!).
            else if (cfg.PowerPercent <= 0.1f || MathF.Abs(movementLocal.Z) < 0.01f)
            {
                SetThrottleControl(wheel, 0f);
            }
        }
    }

    private static void ApplySteeringPostfix(WheelCornerModuleComponent __instance)
    {
        if (Interlocked.Exchange(ref _loggedSteer, 1) == 0)
            Log.Write("ApplySteeringToPhysics hook active.");

        if (!Configs.TryGetValue(__instance, out WheelConfig? cfg))
            return;

        ApplyCustomSteeringAngle(__instance, cfg);
    }

    private static void UpdatePropulsionControllerPostfix(WheelCornerModuleComponent __instance)
    {
        if (PropulsionAccessor == null)
            return;

        if (!Configs.TryGetValue(__instance, out WheelConfig? cfg))
            return;

        if (!PropulsionAccessor.TryRead(__instance.Data, out float targetSpin, out float torque))
            return;

        float powerFactor = Math.Clamp(cfg.PowerPercent / 100f, 0f, 1f);
        if (powerFactor <= 0.001f)
        {
            PropulsionAccessor.Remove(__instance.Data);
            return;
        }

        // Power controls TangentialAccelerationRate (up to 2.0x MaxAccelerationRate, ~20 m/s^2 vs vanilla's 1 m/s^2)
        // so vanilla SE2's mass-scaled, hill-compensated torque and stuck-ramp stay Havok-stable without
        // slamming 675 kN*m emergency torque into the bidirectional velocity motor every tick.
        float maxTorque = __instance.Definition.MaxTorque;
        float speedLimit = __instance.Definition.PropulsionController?.PropulsionSpeedLimit ?? (MathF.PI * 40f);
        float newTorque = Math.Clamp(torque, 0f, maxTorque * powerFactor);
        float newTargetSpin = targetSpin;

        bool hasOverride = MathF.Abs(cfg.PropulsionOverridePercent) > 0.05f;
        if (hasOverride)
        {
            float dirSign = MathF.Sign(newTargetSpin);
            if (dirSign != 0f)
            {
                float ovMag = Math.Clamp(MathF.Abs(cfg.PropulsionOverridePercent) / 100f, 0.01f, 1f);
                float desiredMaxSpin = speedLimit * ovMag;
                if (MathF.Abs(newTargetSpin) > desiredMaxSpin)
                    newTargetSpin = dirSign * desiredMaxSpin;

                float currentSpinInDir = __instance.CurrentSpinSpeed * dirSign;
                if (currentSpinInDir >= desiredMaxSpin)
                {
                    newTorque = 0f;
                }
                else
                {
                    // Gentle taper near the override cruise speed so speed holds smoothly.
                    float ratio = desiredMaxSpin > 0.01f ? Math.Clamp(currentSpinInDir / desiredMaxSpin, 0f, 1f) : 1f;
                    float taper = ratio > 0.85f ? Math.Clamp((1f - ratio) / 0.15f, 0f, 1f) : 1f;
                    newTorque *= taper;
                }
            }
        }

        if (Interlocked.Exchange(ref _loggedPropulsion, 1) == 0)
        {
            float maxAccel = __instance.Definition.PropulsionController?.MaxAccelerationRate ?? 0f;
            Log.Write($"UpdatePropulsionController active: MaxTorque={maxTorque:F0}, Torque={newTorque:F0}, AccelRate={__instance.TangentialAccelerationRate:F1}/{maxAccel:F1}, TargetSpin={newTargetSpin:F1}, SpeedLimit={speedLimit:F1}");
        }

        PropulsionAccessor.Write(__instance.Data, newTargetSpin, newTorque);
    }

    private static void CreateConstraintPostfix(WheelCornerModuleComponent __instance)
    {
        if (Configs.TryGetValue(__instance, out WheelConfig? existing) &&
            MathF.Abs(existing.HeightOffsetMeters) > 0.002f)
        {
            existing.AppliedHeightOffsetMeters = 0f;
            existing.HeightDirty = true;
        }

        // Enqueue every newly initialized/streamed wheel; the server tick filters to the server scene
        // and restores saved settings once GridIdData and the active world store are ready.
        PendingRestores.Enqueue((new WeakReference<WheelCornerModuleComponent>(__instance), 15));
    }

    private static void ServerTickPrefix()
    {
        Session? server = Sessions.Server;
        if (server == null || !server.Scene.IsCurrentThreadDCS())
            return;

        if (Interlocked.Exchange(ref _loggedServerTick, 1) == 0)
            Log.Write("In-process server tick hook active.");

        bool isNewSession = _lastServerSession == null ||
                            !_lastServerSession.TryGetTarget(out var prevServer) ||
                            !ReferenceEquals(prevServer, server);
        if (isNewSession)
        {
            Persistence.FlushNow();
            _lastServerSession = new WeakReference<Session>(server);
            SingleSnapshots.Clear();
            _initialWorldScanDone = false;
            SyncActiveWorld(server, isNewSession: true);
        }

        _tickCounter++;

        // Periodically verify world identity (handles Save-As / first save changing PersistentID mid-session).
        if (!isNewSession && (!Persistence.HasActiveWorld || _tickCounter % 30 == 0))
            SyncActiveWorld(server, isNewSession: false);

        // Once the active world file is loaded, scan all already-loaded wheels once to restore saved configs.
        if (!_initialWorldScanDone && Persistence.HasActiveWorld)
        {
            _initialWorldScanDone = true;
            ScanWorldForSavedWheels(server);
        }

        // Restore any wheels newly added/streamed in via CreateConstraintPostfix.
        if (!PendingRestores.IsEmpty && Persistence.HasActiveWorld)
            DrainPendingRestores(server);

        // 1. Apply any pending commands from the client UI / BuildVision thread.
        bool processedAnyCommand = DrainCommands(server);

        // 2. Service tracked wheels (constraint rebuilds, power/stiffness sync, propulsion override).
        UpdateTrackedWheels(server);

        // 3. Publish fresh inspector & BuildVision snapshots if dirty or periodically (10 Hz while watching).
        if (_snapshotDirty || processedAnyCommand || (_tickCounter % 6 == 0 && HasWatchedEntities()))
        {
            _snapshotDirty = false;
            PublishSnapshot(server);
            PublishBuildVisionSnapshot(server);
        }
    }

    private static void PublishBuildVisionSnapshot(Session server)
    {
        EntityId? target;
        lock (WatchLock)
            target = _bvWatchedId;

        if (!target.HasValue)
            return;

        ISecureEntityIds? secureIds = FindSecureEntityIds(server);
        if (secureIds == null)
            return;

        Entity? entity = secureIds.TryGetEntity(target.Value, null);
        WheelCornerModuleComponent? wheel = FindWheelComponent(entity);
        if (wheel == null)
            return;

        WheelConfig cfg = GetOrCreateConfig(wheel);
        TrackWheel(wheel);

        if (!cfg.StrengthDirty)
            cfg.StrengthPercent = Math.Clamp(wheel.SuspensionStiffness * 100f, 0f, 100f);

        StoreSingleSnapshot(target.Value, cfg);
    }

    private static void StoreSingleSnapshot(EntityId id, WheelConfig cfg)
    {
        SingleSnapshots[id] = new WheelInspectorSnapshot(
            WheelCount: 1,
            SteeringEnabled: cfg.SteeringEnabled,
            SteeringMixed: false,
            SteeringOnCount: cfg.SteeringEnabled ? 1 : 0,
            InvertSteering: cfg.InvertSteering,
            InvertSteeringMixed: false,
            InvertSteeringOnCount: cfg.InvertSteering ? 1 : 0,
            PowerPercent: cfg.PowerPercent,
            HeightOffsetMeters: cfg.HeightOffsetMeters,
            MaxHeightOffsetMeters: cfg.MaxHeightOffsetMeters,
            StrengthPercent: cfg.StrengthPercent,
            MaxSteerAngleDeg: cfg.MaxSteerAngleDeg,
            PropulsionOverridePercent: cfg.PropulsionOverridePercent,
            Version: Interlocked.Increment(ref _snapshotVersion));
    }

    // -------------------------------------------------------------------------
    // Server-thread command handling & per-tick updates
    // -------------------------------------------------------------------------

    private static bool DrainCommands(Session server)
    {
        if (CommandQueue.IsEmpty)
            return false;

        ISecureEntityIds? secureIds = FindSecureEntityIds(server);
        bool any = false;

        while (CommandQueue.TryDequeue(out ServerWheelCommand cmd))
        {
            any = true;
            if (secureIds == null)
                continue;

            foreach (EntityId id in cmd.TargetEntityIds)
            {
                Entity? entity = secureIds.TryGetEntity(id, null);
                WheelCornerModuleComponent? wheel = FindWheelComponent(entity);
                if (wheel == null)
                    continue;

                WheelConfig cfg = GetOrCreateConfig(wheel);
                TrackWheel(wheel);
                cfg.UserModified = true;
                cfg.PersistenceLookupPending = false;

                switch (cmd.Kind)
                {
                    case WheelCommandKind.SetSteering:
                        cfg.SteeringEnabled = cmd.BoolValue;
                        if (!cfg.SteeringEnabled)
                            cfg.SteeringZeroPending = true;
                        break;

                    case WheelCommandKind.SetInvertSteering:
                        cfg.InvertSteering = cmd.BoolValue;
                        break;

                    case WheelCommandKind.SetPower:
                        cfg.PowerPercent = Math.Clamp(cmd.FloatValue, 0f, 100f);
                        cfg.PowerDirty = true;
                        break;

                    case WheelCommandKind.SetHeightOffset:
                        cfg.HeightOffsetMeters = Math.Clamp(cmd.FloatValue, -cfg.MaxHeightOffsetMeters, cfg.MaxHeightOffsetMeters);
                        cfg.HeightDirty = true;
                        break;

                    case WheelCommandKind.SetStrength:
                        cfg.StrengthPercent = Math.Clamp(cmd.FloatValue, 0f, 100f);
                        cfg.StrengthDirty = true;
                        break;

                    case WheelCommandKind.SetMaxSteerAngle:
                        cfg.MaxSteerAngleDeg = Math.Clamp(cmd.FloatValue, 0f, 60f);
                        cfg.MaxSteerDirty = true;
                        break;

                    case WheelCommandKind.SetPropulsionOverride:
                        cfg.PropulsionOverridePercent = Math.Clamp(cmd.FloatValue, -100f, 100f);
                        break;

                    case WheelCommandKind.ResetDefaults:
                        cfg.ResetToDefaults();
                        break;
                }

                PersistWheelConfig(wheel, cfg, remove: cmd.Kind == WheelCommandKind.ResetDefaults);
                StoreSingleSnapshot(id, cfg);
            }
        }

        return any;
    }

    private static void UpdateTrackedWheels(Session server)
    {
        List<WheelCornerModuleComponent>? snapshot = null;
        lock (TrackedLock)
        {
            for (int i = TrackedWheels.Count - 1; i >= 0; i--)
            {
                if (!TrackedWheels[i].TryGetTarget(out WheelCornerModuleComponent? wheel) ||
                    wheel.Entity?.Scene == null ||
                    !ReferenceEquals(wheel.Entity.Scene, server.Scene) ||
                    wheel.CubeBlock?.Grid == null)
                {
                    TrackedWheels.RemoveAt(i);
                    if (wheel != null)
                        TrackedSet.Remove(wheel);
                    continue;
                }
                (snapshot ??= new List<WheelCornerModuleComponent>(TrackedWheels.Count)).Add(wheel);
            }
        }

        if (snapshot == null)
            return;

        for (int i = 0; i < snapshot.Count; i++)
        {
            WheelCornerModuleComponent wheel = snapshot[i];
            if (!Configs.TryGetValue(wheel, out WheelConfig? cfg))
                continue;

            // Deferred saved-settings lookup if GridIdData or WorldKey wasn't ready when the config was first created.
            if (cfg.PersistenceLookupPending && !cfg.UserModified && Persistence.HasActiveWorld)
                TryApplySavedToConfig(wheel, cfg);

            // Sync Power with SE2's TangentialAccelerationRate (100% = 2.0x MaxAccelerationRate, ~20 m/s^2 vs vanilla's 1 m/s^2).
            // When Power = 0%, keep a moderate TangentialAccelerationRate so UpdateBraking() still provides normal braking force
            // while CollectInputPostfix + UpdatePropulsionControllerPostfix keep the propulsion motor completely disengaged.
            if (cfg.PowerDirty)
            {
                cfg.PowerDirty = false;
                float maxAccel = wheel.Definition.PropulsionController?.MaxAccelerationRate ?? 10f;
                if (maxAccel < 1f)
                    maxAccel = 10f;
                float pct = Math.Clamp(cfg.PowerPercent / 100f, 0f, 1f);
                wheel.TangentialAccelerationRate = pct <= 0.001f
                    ? maxAccel * 0.5f
                    : MathF.Max(0.5f, maxAccel * 2.0f * pct);
            }

            // Sync Strength with SE2's stock SuspensionStiffness.
            if (cfg.StrengthDirty)
            {
                cfg.StrengthDirty = false;
                float clamped = Math.Clamp(cfg.StrengthPercent / 100f, 0f, 1f);
                wheel.SetSuspensionStiffness(clamped);
            }
            else
            {
                cfg.StrengthPercent = Math.Clamp(wheel.SuspensionStiffness * 100f, 0f, 100f);
            }

            // Center steering immediately when turned OFF.
            if (cfg.SteeringZeroPending)
            {
                cfg.SteeringZeroPending = false;
                SetSteeringControl?.Invoke(wheel, 0f);
            }

            // Reapply Max Steer Angle immediately (updates both live steering angle and steering speed delta).
            if (cfg.MaxSteerDirty)
            {
                cfg.MaxSteerDirty = false;
                UpdateMaxSteerDelta(wheel, cfg);
                ApplyCustomSteeringAngle(wheel, cfg);
            }

            // Rebuild Havok wheel constraint when Height Offset changed (throttled while dragging).
            if (cfg.HeightRebuildCooldown > 0)
                cfg.HeightRebuildCooldown--;

            if (cfg.HeightDirty && cfg.HeightRebuildCooldown == 0)
            {
                if (MathF.Abs(cfg.HeightOffsetMeters - cfg.AppliedHeightOffsetMeters) > 0.002f)
                {
                    if (RebuildWheelConstraint(wheel, cfg.HeightOffsetMeters))
                    {
                        cfg.AppliedHeightOffsetMeters = cfg.HeightOffsetMeters;
                        cfg.HeightRebuildCooldown = 3;
                        cfg.HeightDirty = false;
                    }
                    else
                    {
                        // Retry shortly if the wheel's physics constraint wasn't ready yet right after load.
                        cfg.HeightRebuildCooldown = 2;
                    }
                }
                else
                {
                    cfg.HeightDirty = false;
                }
            }

            // Drive continuous Propulsion Override (even when not seated or not holding W/S).
            if (MathF.Abs(cfg.PropulsionOverridePercent) > 0.05f && cfg.PowerPercent > 0.1f)
            {
                if (!wheel.IsParked && SetThrottleControl != null && SetBrakingControl != null)
                {
                    Quaternion refOrient = GetReferenceOrientation(wheel.CubeBlock.Grid);
                    float throttle = ComputeOverrideThrottle(wheel, refOrient, cfg.PropulsionOverridePercent / 100f);
                    SetThrottleControl(wheel, throttle);
                    SetBrakingControl(wheel, 0f);
                    cfg.WasOverrideActive = true;
                }
            }
            else if (cfg.WasOverrideActive)
            {
                cfg.WasOverrideActive = false;
                SetThrottleControl?.Invoke(wheel, 0f);
            }
        }
    }

    private static void PublishSnapshot(Session server)
    {
        EntityId[] ids;
        lock (WatchLock)
            ids = _watchedEntityIds;

        if (ids.Length == 0)
        {
            _latestSnapshot = null;
            return;
        }

        ISecureEntityIds? secureIds = FindSecureEntityIds(server);
        if (secureIds == null)
            return;

        int count = 0;
        int steerOnCount = 0;
        int invertOnCount = 0;
        float sumPower = 0f;
        float sumHeight = 0f;
        float minMaxHeight = float.MaxValue;
        float sumStrength = 0f;
        float sumMaxSteer = 0f;
        float sumOverride = 0f;

        foreach (EntityId id in ids)
        {
            Entity? entity = secureIds.TryGetEntity(id, null);
            WheelCornerModuleComponent? wheel = FindWheelComponent(entity);
            if (wheel == null)
                continue;

            WheelConfig cfg = GetOrCreateConfig(wheel);
            TrackWheel(wheel);

            if (!cfg.StrengthDirty)
                cfg.StrengthPercent = Math.Clamp(wheel.SuspensionStiffness * 100f, 0f, 100f);

            count++;
            if (cfg.SteeringEnabled) steerOnCount++;
            if (cfg.InvertSteering) invertOnCount++;
            sumPower += cfg.PowerPercent;
            sumHeight += cfg.HeightOffsetMeters;
            if (cfg.MaxHeightOffsetMeters < minMaxHeight) minMaxHeight = cfg.MaxHeightOffsetMeters;
            sumStrength += cfg.StrengthPercent;
            sumMaxSteer += cfg.MaxSteerAngleDeg;
            sumOverride += cfg.PropulsionOverridePercent;
        }

        if (count == 0)
        {
            _latestSnapshot = null;
            return;
        }

        bool mixed = steerOnCount > 0 && steerOnCount < count;
        bool steerEnabled = steerOnCount == count;
        bool invertMixed = invertOnCount > 0 && invertOnCount < count;
        bool invertEnabled = invertOnCount == count;
        float maxH = minMaxHeight < float.MaxValue ? minMaxHeight : 0.5f;

        WheelInspectorSnapshot? prev = _latestSnapshot;
        if (prev != null &&
            prev.WheelCount == count &&
            prev.SteeringEnabled == steerEnabled &&
            prev.SteeringMixed == mixed &&
            prev.SteeringOnCount == steerOnCount &&
            prev.InvertSteering == invertEnabled &&
            prev.InvertSteeringMixed == invertMixed &&
            prev.InvertSteeringOnCount == invertOnCount &&
            MathF.Abs(prev.PowerPercent - (sumPower / count)) < 0.05f &&
            MathF.Abs(prev.HeightOffsetMeters - (sumHeight / count)) < 0.002f &&
            MathF.Abs(prev.MaxHeightOffsetMeters - maxH) < 0.002f &&
            MathF.Abs(prev.StrengthPercent - (sumStrength / count)) < 0.1f &&
            MathF.Abs(prev.MaxSteerAngleDeg - (sumMaxSteer / count)) < 0.05f &&
            MathF.Abs(prev.PropulsionOverridePercent - (sumOverride / count)) < 0.05f)
        {
            return;
        }

        _latestSnapshot = new WheelInspectorSnapshot(
            WheelCount: count,
            SteeringEnabled: steerEnabled,
            SteeringMixed: mixed,
            SteeringOnCount: steerOnCount,
            InvertSteering: invertEnabled,
            InvertSteeringMixed: invertMixed,
            InvertSteeringOnCount: invertOnCount,
            PowerPercent: sumPower / count,
            HeightOffsetMeters: sumHeight / count,
            MaxHeightOffsetMeters: maxH,
            StrengthPercent: sumStrength / count,
            MaxSteerAngleDeg: sumMaxSteer / count,
            PropulsionOverridePercent: sumOverride / count,
            Version: Interlocked.Increment(ref _snapshotVersion));
    }

    // -------------------------------------------------------------------------
    // Havok wheel constraint rebuild for Height Offset
    // -------------------------------------------------------------------------

    private static bool RebuildWheelConstraint(WheelCornerModuleComponent wheel, float heightOffsetMeters)
    {
        if (ConstraintField == null || SuspensionField == null || PhysicsField == null ||
            PropulsionMotorField == null || GetWheelPivot == null || ConstraintDataAccessor == null)
            return false;

        Entity? wheelEntity = wheel.WheelEntity;
        Entity? blockEntity = wheel.Entity;
        if (wheelEntity == null || blockEntity == null)
            return false;

        Entity? topWheel = wheelEntity.GetTopLevelParent();
        Entity? topChassis = blockEntity.GetTopLevelParent();
        if (topWheel == null || topChassis == null)
            return false;

        if (ConstraintField.GetValue(wheel) is not IPhysicsConstraint oldConstraint)
            return false;
        if (PhysicsField.GetValue(wheel) is not IPhysics physics)
            return false;
        if (PropulsionMotorField.GetValue(wheel) is not IVelocityConstraintMotor motor)
            return false;
        if (SuspensionField.GetValue(wheel) is not WheelCornerModuleComponent.SuspensionInfo suspension)
            return false;

        IWheelConstraint oldWc = oldConstraint.Get<IWheelConstraint>();
        float curSteer = oldWc.SteeringAngle;
        float curStiff = oldWc.SuspensionStrengthFactor;
        float curDamp = oldWc.SuspensionDampingFactor;
        bool curMotorEnabled = oldWc.MotorEnabled;
        bool curFrictionEnabled = oldWc.FrictionEnabled;
        float curMaxFriction = oldWc.MaxFrictionTorque;

        RelativeTransform wheelPivot = GetWheelPivot(wheel, wheelEntity);

        Vector3 axleA = wheelPivot.Orientation.GetRight();
        RelativeTransform relTransform = wheel.Data.Get<RelativeTransform>() * suspension.IdleTransform;
        Vector3 up = relTransform.Orientation.GetUp();
        Vector3 axleB = relTransform.Orientation.GetRight();
        Vector3 shiftedPivotB = relTransform.Position + up * heightOffsetMeters;

        // Destroy old constraint first so the shared propulsion motor is never owned by two constraints at once.
        physics.DestroyConstraint(oldConstraint);

        IPhysicsConstraint newConstraint = physics.AllocateConstraint(
            topWheel.DEntity,
            topChassis.DEntity,
            new WheelConstraintArgs
            {
                PivotA = wheelPivot.Position,
                PivotB = shiftedPivotB,
                AxleA = axleA,
                AxleB = axleB,
                SuspensionAxisB = up,
                SteeringAxisB = up,
                MinSuspensionLimit = 0f,
                MaxSuspensionLimit = suspension.LineOfTravel.Length,
                SuspensionStrengthFactor = curStiff,
                SuspensionDampingFactor = curDamp,
                InitialSteeringAngle = curSteer,
                Motor = motor,
                FrictionEnabled = curFrictionEnabled,
                MaxFrictionTorque = curMaxFriction
            });

        IWheelConstraint newWc = newConstraint.Get<IWheelConstraint>();
        newWc.MotorEnabled = curMotorEnabled;
        newWc.SteeringAngle = curSteer;

        ConstraintField.SetValue(wheel, newConstraint);
        ConstraintDataAccessor.TryReplaceWheelConstraint(wheel.Data, newWc);
        return true;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static WheelConfig GetOrCreateConfig(WheelCornerModuleComponent wheel)
    {
        if (Configs.TryGetValue(wheel, out WheelConfig? existing))
            return existing;

        CubeGridComponent? grid = wheel.CubeBlock?.Grid;
        Quaternion refOrient = grid != null ? GetReferenceOrientation(grid) : Quaternion.Identity;
        Vector3 pivot = (grid != null && GetWheelsPivot != null) ? GetWheelsPivot(grid) : Vector3.Zero;
        return GetOrCreateConfig(wheel, refOrient, pivot);
    }

    private static WheelConfig GetOrCreateConfig(WheelCornerModuleComponent wheel, Quaternion refOrient, Vector3 wheelsPivot)
    {
        if (Configs.TryGetValue(wheel, out WheelConfig? existing))
            return existing;

        lock (TrackedLock)
        {
            if (Configs.TryGetValue(wheel, out existing))
                return existing;

            float defMaxSteerDeg = Math.Clamp(MathHelper.ToDegrees(wheel.Definition.MaxSteeringAngle), 0f, 60f);
            bool isFront = ComputeForwardDot(wheel, refOrient, wheelsPivot) > 1e-6f;

            float travelLen = 0.5f;
            if (SuspensionField?.GetValue(wheel) is WheelCornerModuleComponent.SuspensionInfo susp && susp.LineOfTravel.Length > 0.01f)
                travelLen = susp.LineOfTravel.Length;

            float maxOffset = MathF.Max(0.30f, MathF.Round(travelLen, 2));

            var cfg = new WheelConfig
            {
                SteeringEnabled = isFront,
                DefaultSteeringEnabled = isFront,
                InvertSteering = !isFront,
                DefaultInvertSteering = !isFront,
                PowerPercent = 100f,
                HeightOffsetMeters = 0f,
                AppliedHeightOffsetMeters = 0f,
                MaxHeightOffsetMeters = maxOffset,
                StrengthPercent = Math.Clamp(wheel.SuspensionStiffness * 100f, 0f, 100f),
                MaxSteerAngleDeg = defMaxSteerDeg,
                DefaultMaxSteerAngleDeg = defMaxSteerDeg,
                PropulsionOverridePercent = 0f
            };

            TryApplySavedToConfig(wheel, cfg);

            Configs.AddOrUpdate(wheel, cfg);
            if (TrackedSet.Add(wheel))
                TrackedWheels.Add(new WeakReference<WheelCornerModuleComponent>(wheel));
            return cfg;
        }
    }

    // -------------------------------------------------------------------------
    // Per-world & per-grid persistence helpers (server thread)
    // -------------------------------------------------------------------------

    private static void SyncActiveWorld(Session server, bool isNewSession)
    {
        GameSaveInfoSessionComponent? saveInfo = FindSaveInfo(server);
        if (saveInfo == null)
            return;

        string? worldKey = WheelPersistenceStore.BuildWorldKey(saveInfo.PersistentID, saveInfo.SaveName);
        if (string.IsNullOrEmpty(worldKey))
            return;

        if (isNewSession)
        {
            Persistence.LoadWorld(worldKey, saveInfo.SaveName);
            return;
        }

        if (!Persistence.HasActiveWorld)
        {
            Persistence.LoadWorld(worldKey, saveInfo.SaveName);
            ReRecordModifiedWheels();
            return;
        }

        if (!string.Equals(Persistence.ActiveWorldKey, worldKey, StringComparison.Ordinal))
        {
            // PersistentID changed inside the same live session (e.g., Save As or first save of a new world).
            Persistence.MigrateActiveWorld(worldKey, saveInfo.SaveName);
        }
    }

    private static void ScanWorldForSavedWheels(Session server)
    {
        int restored = 0;
        try
        {
            foreach (Entity entity in server.GetEntitiesOfType<WheelCornerModuleComponent>())
            {
                WheelCornerModuleComponent? wheel = FindWheelComponent(entity);
                if (wheel == null || wheel.CubeBlock?.Grid == null)
                    continue;

                if (TryGetWheelPersistenceKey(wheel, out int gridId, out string blockKey, out _) &&
                    Persistence.TryGet(gridId, blockKey, out _))
                {
                    WheelConfig cfg = GetOrCreateConfig(wheel);
                    if (cfg.PersistenceLookupPending && !cfg.UserModified)
                        TryApplySavedToConfig(wheel, cfg);
                    TrackWheel(wheel);
                    restored++;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write($"World wheel scan error: {ex.Message}");
        }

        if (restored > 0)
            Log.Write($"Restored saved settings for {restored} wheel(s) on world load.");
    }

    private static void DrainPendingRestores(Session server)
    {
        List<(WeakReference<WheelCornerModuleComponent> Wheel, int Retries)>? retryLater = null;
        int count = PendingRestores.Count;

        for (int i = 0; i < count && PendingRestores.TryDequeue(out var entry); i++)
        {
            if (!entry.Wheel.TryGetTarget(out WheelCornerModuleComponent? wheel))
                continue;

            if (wheel.Entity?.Scene == null || !ReferenceEquals(wheel.Entity.Scene, server.Scene))
                continue;

            if (wheel.CubeBlock?.Grid == null)
            {
                if (entry.Retries > 0)
                    (retryLater ??= new()).Add((entry.Wheel, entry.Retries - 1));
                continue;
            }

            if (!TryGetWheelPersistenceKey(wheel, out int gridId, out string blockKey, out _))
            {
                if (entry.Retries > 0)
                    (retryLater ??= new()).Add((entry.Wheel, entry.Retries - 1));
                continue;
            }

            if (Persistence.TryGet(gridId, blockKey, out _))
            {
                WheelConfig cfg = GetOrCreateConfig(wheel);
                if (cfg.PersistenceLookupPending && !cfg.UserModified)
                    TryApplySavedToConfig(wheel, cfg);
                TrackWheel(wheel);
            }
        }

        if (retryLater != null)
        {
            for (int i = 0; i < retryLater.Count; i++)
                PendingRestores.Enqueue(retryLater[i]);
        }
    }

    private static void TryApplySavedToConfig(WheelCornerModuleComponent wheel, WheelConfig cfg)
    {
        if (!Persistence.HasActiveWorld)
            return;

        if (!TryGetWheelPersistenceKey(wheel, out int gridId, out string blockKey, out _))
            return;

        if (Persistence.TryGet(gridId, blockKey, out SavedWheelSettings? saved) && saved != null)
        {
            float currentStiffnessPct = Math.Clamp(wheel.SuspensionStiffness * 100f, 0f, 100f);
            cfg.ApplySaved(saved, currentStiffnessPct);
        }
        else
        {
            cfg.PersistenceLookupPending = false;
        }
    }

    private static void PersistWheelConfig(WheelCornerModuleComponent wheel, WheelConfig cfg, bool remove)
    {
        if (!Persistence.HasActiveWorld)
            return;

        if (!TryGetWheelPersistenceKey(wheel, out int gridId, out string blockKey, out string gridName))
            return;

        if (remove)
            Persistence.Remove(gridId, blockKey);
        else
            Persistence.Set(gridId, gridName, blockKey, SavedWheelSettings.FromConfig(cfg));
    }

    private static void ReRecordModifiedWheels()
    {
        lock (TrackedLock)
        {
            for (int i = 0; i < TrackedWheels.Count; i++)
            {
                if (!TrackedWheels[i].TryGetTarget(out WheelCornerModuleComponent? wheel))
                    continue;
                if (Configs.TryGetValue(wheel, out WheelConfig? cfg) && cfg.UserModified)
                    PersistWheelConfig(wheel, cfg, remove: false);
            }
        }
    }

    private static bool TryGetWheelPersistenceKey(
        WheelCornerModuleComponent wheel,
        out int gridId,
        out string blockKey,
        out string gridName)
    {
        gridId = -1;
        blockKey = string.Empty;
        gridName = string.Empty;

        var block = wheel.CubeBlock;
        var grid = block?.Grid;
        if (block == null || grid == null)
            return false;

        gridId = GridHelper.GetGridId(grid.Data);
        if (gridId < 0)
            return false;

        Vector3I min = block.AABB.Min;
        blockKey = WheelPersistenceStore.MakeBlockKey(min.X, min.Y, min.Z);
        gridName = grid.DisplayName.ToString() ?? string.Empty;
        return true;
    }

    private static GameSaveInfoSessionComponent? FindSaveInfo(Session server)
    {
        foreach (object comp in server.SessionComponents.Components)
        {
            if (comp is GameSaveInfoSessionComponent info)
                return info;
        }
        return null;
    }

    private static void TrackWheel(WheelCornerModuleComponent wheel)
    {
        lock (TrackedLock)
        {
            if (TrackedSet.Add(wheel))
                TrackedWheels.Add(new WeakReference<WheelCornerModuleComponent>(wheel));
        }
    }

    private static void ApplyCustomSteeringAngle(WheelCornerModuleComponent wheel, WheelConfig cfg)
    {
        if (ConstraintField?.GetValue(wheel) is not IPhysicsConstraint constraint)
            return;

        float maxRad = MathHelper.ToRadians(Math.Clamp(cfg.MaxSteerAngleDeg, 0f, 60f));
        constraint.Get<IWheelConstraint>().SteeringAngle = wheel.CurrentSteeringRatio * maxRad;
    }

    private static void UpdateMaxSteerDelta(WheelCornerModuleComponent wheel, WheelConfig cfg)
    {
        if (SteerControlAccessor == null || GameTimeField?.GetValue(wheel) is not IGameTime gameTime)
            return;

        float maxRad = MathF.Max(MathHelper.ToRadians(1f), MathHelper.ToRadians(Math.Clamp(cfg.MaxSteerAngleDeg, 0f, 60f)));
        float delta = (float)((double)(wheel.Definition.SteeringSpeed / maxRad) * gameTime.DeltaTime.TotalSeconds);
        SteerControlAccessor.SetMaxPerFrameDelta(wheel.Data, Math.Clamp(delta, 0.001f, 1f));
    }

    private static float ComputeForwardDot(WheelCornerModuleComponent wheel, Quaternion refOrient, Vector3 wheelsPivot)
    {
        RelativeTransform idle = RelativeTransform.Identity;
        if (SuspensionField?.GetValue(wheel) is WheelCornerModuleComponent.SuspensionInfo susp)
            idle = susp.IdleTransform;

        Vector3 offset = (wheel.Data.GetRelativeTransform() * idle).Position - wheelsPivot;
        Vector3 local = Vector3.Transform(offset, Quaternion.Inverse(refOrient));
        return Vector3.Forward.Dot(local);
    }

    private static float ComputeOverrideThrottle(WheelCornerModuleComponent wheel, Quaternion refOrient, float overrideNormalized)
    {
        Quaternion wheelRelOrient = Quaternion.Conjugate(refOrient) * wheel.Data.GetRelativeTransform().Orientation;
        float forwardSign = Vector3.Forward.Dot(wheelRelOrient.GetForward());
        // Match SE2's CollectInput convention: forward movement gives +1 on forward-facing wheels, -1 on mirrored wheels.
        float sign = forwardSign >= 0f ? 1f : -1f;
        return Math.Clamp(sign * overrideNormalized, -1f, 1f);
    }

    private static Quaternion GetReferenceOrientation(CubeGridComponent grid)
    {
        if (grid.Data.TryGet<ControlReferenceOrientation>(out var orient))
            return orient.Orientation;
        return Quaternion.Identity;
    }

    private static ISecureEntityIds? FindSecureEntityIds(Session server)
    {
        foreach (object comp in server.SessionComponents.Components)
        {
            if (comp is ISecureEntityIds secure)
                return secure;
        }
        return null;
    }

    /// <summary>
    /// Safe component scan: avoids entity.TryGet&lt;T&gt;() which asserts on components without a default tag.
    /// </summary>
    private static WheelCornerModuleComponent? FindWheelComponent(Entity? entity)
    {
        if (entity == null)
            return null;
        foreach (object comp in entity.Components)
        {
            if (comp is WheelCornerModuleComponent w)
                return w;
        }
        return null;
    }

    private static bool HasWatchedEntities()
    {
        lock (WatchLock)
            return _watchedEntityIds.Length > 0 || _bvWatchedId.HasValue;
    }
}
