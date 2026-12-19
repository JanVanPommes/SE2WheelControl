using System.Collections;
using System.Diagnostics;
using System.Reflection;
using Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel;
using Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.BlockDetails;
using Keen.VRage.Multiplayer.SecureIds;
using SE2Core;

namespace SE2WheelControls.Game;

/// <summary>
/// Optional integration with the Build Vision plugin (ClientPlugin.BvMenu).
/// When BuildVision.dll is installed, replaces the 3 stock WheelBlockDetailModel rows
/// (Damping, Stiffness, Acceleration) with our 7 SE1 wheel settings directly inside the
/// Build Vision HUD menu (Peek, Scroll, Ctrl/Shift/Ctrl+Shift multipliers, LMB toggle/confirm, RMB cancel).
/// If BuildVision.dll is not installed, this feature stays cleanly OFF with zero impact on the rest of the plugin.
/// </summary>
internal static class BuildVisionBridge
{
    private sealed class WheelBvProxy : BlockDetailModel
    {
        private const double LocalWriteGraceSeconds = 0.35;

        private readonly EntityId _entityId;
        private readonly EntityId[] _targetArray;

        private bool _steering;
        private bool _invertSteering;
        private float _power = 100f;
        private float _heightOffset;
        private float _maxHeightOffset = 0.5f;
        private float _strength = 50f;
        private float _maxSteerAngle = 20f;
        private float _propulsionOverride;

        private long _lastWriteStamp;
        private long _lastSyncedVersion = -1;

        public WheelBvProxy(EntityId entityId, WheelBlockDetailModel stockModel)
        {
            _entityId = entityId;
            _targetArray = new[] { entityId };
            _strength = Math.Clamp(stockModel.SuspensionStiffness * 100f, 0f, 100f);

            SyncFromServer(force: true);
            WheelController.WatchBuildVisionEntity(entityId);
        }

        public bool Steering
        {
            get { SyncFromServer(); return _steering; }
            set
            {
                _steering = value;
                MarkLocalWrite();
                WheelController.EnqueueCommand(new ServerWheelCommand(_targetArray, WheelCommandKind.SetSteering, 0f, value));
            }
        }

        public bool InvertSteering
        {
            get { SyncFromServer(); return _invertSteering; }
            set
            {
                _invertSteering = value;
                MarkLocalWrite();
                WheelController.EnqueueCommand(new ServerWheelCommand(_targetArray, WheelCommandKind.SetInvertSteering, 0f, value));
            }
        }

        public float Power
        {
            get { SyncFromServer(); return _power; }
            set
            {
                _power = Math.Clamp(value, 0f, 100f);
                MarkLocalWrite();
                WheelController.EnqueueCommand(new ServerWheelCommand(_targetArray, WheelCommandKind.SetPower, _power, false));
            }
        }

        public float HeightOffset
        {
            get { SyncFromServer(); return _heightOffset; }
            set
            {
                _heightOffset = Math.Clamp(value, -_maxHeightOffset, _maxHeightOffset);
                MarkLocalWrite();
                WheelController.EnqueueCommand(new ServerWheelCommand(_targetArray, WheelCommandKind.SetHeightOffset, _heightOffset, false));
            }
        }

        public float Strength
        {
            get { SyncFromServer(); return _strength; }
            set
            {
                _strength = Math.Clamp(value, 0f, 100f);
                MarkLocalWrite();
                WheelController.EnqueueCommand(new ServerWheelCommand(_targetArray, WheelCommandKind.SetStrength, _strength, false));
            }
        }

        public float MaxSteerAngle
        {
            get { SyncFromServer(); return _maxSteerAngle; }
            set
            {
                _maxSteerAngle = Math.Clamp(value, 0f, 60f);
                MarkLocalWrite();
                WheelController.EnqueueCommand(new ServerWheelCommand(_targetArray, WheelCommandKind.SetMaxSteerAngle, _maxSteerAngle, false));
            }
        }

        public float PropulsionOverride
        {
            get { SyncFromServer(); return _propulsionOverride; }
            set
            {
                float clamped = Math.Clamp(value, -100f, 100f);
                // Snap tiny values near zero cleanly to 0% when scrolling back.
                if (MathF.Abs(clamped) < 0.05f)
                    clamped = 0f;
                _propulsionOverride = clamped;
                MarkLocalWrite();
                WheelController.EnqueueCommand(new ServerWheelCommand(_targetArray, WheelCommandKind.SetPropulsionOverride, _propulsionOverride, false));
            }
        }

        public (double? min, double? max) GetRange(string propName)
        {
            SyncFromServer();
            return propName switch
            {
                nameof(Power) => (0.0, 100.0),
                nameof(HeightOffset) => (-_maxHeightOffset, _maxHeightOffset),
                nameof(Strength) => (0.0, 100.0),
                nameof(MaxSteerAngle) => (0.0, 60.0),
                nameof(PropulsionOverride) => (-100.0, 100.0),
                _ => (null, null)
            };
        }

        public string FormatValue(string propName)
        {
            SyncFromServer();
            return propName switch
            {
                nameof(Steering) => _steering ? "On" : "Off",
                nameof(InvertSteering) => _invertSteering ? "On" : "Off",
                nameof(Power) => $"{_power:0.#}%",
                nameof(HeightOffset) => $"{_heightOffset:+0.00;-0.00;0.00} m",
                nameof(Strength) => $"{_strength:0.#}%",
                nameof(MaxSteerAngle) => $"{_maxSteerAngle:0.#}°",
                nameof(PropulsionOverride) => $"{_propulsionOverride:+0.#;-0.#;0}%",
                _ => ""
            };
        }

        private void MarkLocalWrite() => _lastWriteStamp = Stopwatch.GetTimestamp();

        private void SyncFromServer(bool force = false)
        {
            if (!force && _lastWriteStamp != 0 && Stopwatch.GetElapsedTime(_lastWriteStamp).TotalSeconds < LocalWriteGraceSeconds)
                return;

            if (!WheelController.TryGetSingleSnapshot(_entityId, out WheelInspectorSnapshot? snap) || snap == null)
                return;

            if (!force && snap.Version == _lastSyncedVersion)
                return;

            _lastSyncedVersion = snap.Version;
            _steering = snap.SteeringEnabled;
            _invertSteering = snap.InvertSteering;
            _power = snap.PowerPercent;
            _heightOffset = snap.HeightOffsetMeters;
            _maxHeightOffset = MathF.Max(0.25f, MathF.Round(snap.MaxHeightOffsetMeters, 2));
            _strength = snap.StrengthPercent;
            _maxSteerAngle = snap.MaxSteerAngleDeg;
            _propulsionOverride = snap.PropulsionOverridePercent;
        }
    }

    private static readonly (string PropName, string Label)[] ProxyRows =
    {
        (nameof(WheelBvProxy.Steering), "Steering"),
        (nameof(WheelBvProxy.InvertSteering), "Invert Steering"),
        (nameof(WheelBvProxy.Power), "Power"),
        (nameof(WheelBvProxy.HeightOffset), "Height Offset"),
        (nameof(WheelBvProxy.Strength), "Strength"),
        (nameof(WheelBvProxy.MaxSteerAngle), "Max Steer Angle"),
        (nameof(WheelBvProxy.PropulsionOverride), "Propulsion Override")
    };

    private static Type? _rowType;
    private static Type? _rowListType;
    private static FieldInfo? _bvListField;
    private static FieldInfo? _rowModelField;
    private static FieldInfo? _rowPropField;
    private static FieldInfo? _rowLabelField;
    private static (PropertyInfo Prop, string Label)[]? _cachedProps;
    private static int _loggedAttach;

    public static void Declare(Feature f)
    {
        Type? bvMenuType = f.NeedType("ClientPlugin.BvMenu");
        _rowType = bvMenuType?.GetNestedType("Row", BindingFlags.NonPublic | BindingFlags.Public)
            ?? f.NeedType("ClientPlugin.BvMenu+Row");

        _bvListField = f.NeedField(bvMenuType, "list");
        _rowModelField = f.NeedField(_rowType, "Model");
        _rowPropField = f.NeedField(_rowType, "Prop");
        _rowLabelField = f.NeedField(_rowType, "Label");

        if (_rowType != null)
        {
            _rowListType = typeof(List<>).MakeGenericType(_rowType);
            f.Postfix(_rowType, "For", typeof(BuildVisionBridge), nameof(RowForPostfix), args: new[] { typeof(BlockDetailModel) });
            f.Prefix(_rowType, "Range", typeof(BuildVisionBridge), nameof(RowRangePrefix));
            f.Postfix(_rowType, "Format", typeof(BuildVisionBridge), nameof(RowFormatPostfix));
        }

        if (bvMenuType != null)
        {
            f.Postfix(bvMenuType, "Close", typeof(BuildVisionBridge), nameof(BvClosePostfix), args: new[] { typeof(bool) });
        }

        var props = new (PropertyInfo, string)[ProxyRows.Length];
        for (int i = 0; i < ProxyRows.Length; i++)
        {
            PropertyInfo? p = typeof(WheelBvProxy).GetProperty(ProxyRows[i].PropName, BindingFlags.Public | BindingFlags.Instance);
            if (p != null)
                props[i] = (p, ProxyRows[i].Label);
        }
        _cachedProps = props;
    }

    private static void RowForPostfix(BlockDetailModel model, ref object __result)
    {
        if (model is not WheelBlockDetailModel wheelModel)
            return;

        if (_rowType == null || _rowListType == null || _bvListField == null ||
            _rowModelField == null || _rowPropField == null || _rowLabelField == null || _cachedProps == null)
            return;

        if (_bvListField.GetValue(null) is not ControlPanelListModel cpList)
            return;

        EntityId targetId = cpList.InteractedEntity;
        var proxy = new WheelBvProxy(targetId, wheelModel);

        var list = (IList)Activator.CreateInstance(_rowListType)!;
        for (int i = 0; i < _cachedProps.Length; i++)
        {
            var (prop, label) = _cachedProps[i];
            if (prop == null)
                continue;
            object row = Activator.CreateInstance(_rowType)!;
            _rowModelField.SetValue(row, proxy);
            _rowPropField.SetValue(row, prop);
            _rowLabelField.SetValue(row, label);
            list.Add(row);
        }

        __result = list;

        if (Interlocked.Exchange(ref _loggedAttach, 1) == 0)
            Log.Write("Build Vision wheel controls bridge active.");
    }

    private static bool RowRangePrefix(object __instance, ref (double?, double?) __result)
    {
        if (_rowModelField == null || _rowPropField == null)
            return true;

        if (_rowModelField.GetValue(__instance) is not WheelBvProxy proxy)
            return true;

        if (_rowPropField.GetValue(__instance) is not PropertyInfo prop)
            return true;

        __result = proxy.GetRange(prop.Name);
        return false;
    }

    private static void RowFormatPostfix(object __instance, ref string __result)
    {
        if (_rowModelField == null || _rowPropField == null)
            return;

        if (_rowModelField.GetValue(__instance) is not WheelBvProxy proxy)
            return;

        if (_rowPropField.GetValue(__instance) is not PropertyInfo prop)
            return;

        __result = proxy.FormatValue(prop.Name);
    }

    private static void BvClosePostfix()
    {
        WheelController.ClearBuildVisionWatch();
    }
}
