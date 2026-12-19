using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;

namespace SE2WheelControls;

/// <summary>
/// Pure Avalonia UI panel injected into the Terminal Control Panel whenever one or more
/// Wheel Suspension blocks are selected. All labels are in English and match Space Engineers 1.
/// Built strictly on the UI thread; no static Avalonia resources; never sets Control.Tag.
/// </summary>
internal sealed class WheelControlsPanel : Border
{
    private readonly Action<WheelCommandKind, float, bool> _onCommand;

    private readonly SolidColorBrush _bgPanel;
    private readonly SolidColorBrush _borderPanel;
    private readonly SolidColorBrush _fgTitle;
    private readonly SolidColorBrush _fgLabel;
    private readonly SolidColorBrush _fgValue;
    private readonly SolidColorBrush _fgMuted;
    private readonly SolidColorBrush _btnBgOff;
    private readonly SolidColorBrush _btnBgOn;
    private readonly SolidColorBrush _btnBgMixed;
    private readonly SolidColorBrush _btnBorder;
    private readonly SolidColorBrush _btnFg;

    private readonly TextBlock _countLabel;
    private readonly Button _steeringButton;
    private readonly TextBlock _steeringButtonText;
    private readonly Button _invertSteeringButton;
    private readonly TextBlock _invertSteeringButtonText;

    private readonly Slider _powerSlider;
    private readonly TextBlock _powerValue;

    private readonly Slider _heightSlider;
    private readonly TextBlock _heightValue;

    private readonly Slider _strengthSlider;
    private readonly TextBlock _strengthValue;

    private readonly Slider _maxSteerSlider;
    private readonly TextBlock _maxSteerValue;

    private readonly Slider _propulsionSlider;
    private readonly TextBlock _propulsionValue;

    private bool _updating;
    private bool _steeringState;
    private bool _invertSteeringState;
    private long _lastAppliedVersion = -1;

    public WheelControlsPanel(Action<WheelCommandKind, float, bool> onCommand)
    {
        _onCommand = onCommand;

        // Create all brushes on the UI thread (never in static fields).
        _bgPanel = new SolidColorBrush(Color.FromArgb(140, 14, 22, 32));
        _borderPanel = new SolidColorBrush(Color.FromArgb(180, 74, 122, 166));
        _fgTitle = new SolidColorBrush(Color.FromRgb(145, 204, 245));
        _fgLabel = new SolidColorBrush(Color.FromRgb(220, 232, 242));
        _fgValue = new SolidColorBrush(Color.FromRgb(255, 255, 255));
        _fgMuted = new SolidColorBrush(Color.FromRgb(145, 165, 182));
        _btnBgOff = new SolidColorBrush(Color.FromArgb(220, 38, 48, 60));
        _btnBgOn = new SolidColorBrush(Color.FromArgb(230, 42, 118, 78));
        _btnBgMixed = new SolidColorBrush(Color.FromArgb(230, 128, 96, 36));
        _btnBorder = new SolidColorBrush(Color.FromArgb(200, 96, 140, 178));
        _btnFg = new SolidColorBrush(Color.FromRgb(240, 246, 252));

        Background = _bgPanel;
        BorderBrush = _borderPanel;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(3);
        Margin = new Thickness(0, 10, 10, 12);
        Padding = new Thickness(12, 10, 12, 12);
        HorizontalAlignment = HorizontalAlignment.Stretch;

        var root = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        // Header row: Title + count + Reset button
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var title = new TextBlock
        {
            Text = "WHEEL SETTINGS",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = _fgTitle,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(title, 0);
        header.Children.Add(title);

        _countLabel = new TextBlock
        {
            Text = "",
            FontSize = 12,
            Foreground = _fgMuted,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 10, 0)
        };
        Grid.SetColumn(_countLabel, 1);
        header.Children.Add(_countLabel);

        var resetAllBtn = MakeButton("Reset", 62, 24, _btnBgOff, out _);
        resetAllBtn.Click += (_, _) =>
        {
            if (!_updating)
                _onCommand(WheelCommandKind.ResetDefaults, 0f, false);
        };
        Grid.SetColumn(resetAllBtn, 2);
        header.Children.Add(resetAllBtn);
        root.Children.Add(header);

        // 1. Steering ON / OFF
        var steerRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        steerRow.Children.Add(new TextBlock
        {
            Text = "Steering",
            FontSize = 13,
            Foreground = _fgLabel,
            VerticalAlignment = VerticalAlignment.Center
        });
        _steeringButton = MakeButton("ON", 112, 28, _btnBgOn, out _steeringButtonText);
        _steeringButton.Click += (_, _) =>
        {
            if (_updating)
                return;
            bool next = !_steeringState;
            SetToggleVisual(_steeringButton, _steeringButtonText, ref _steeringState, next, mixed: false, onCount: 0, total: 0);
            _onCommand(WheelCommandKind.SetSteering, 0f, next);
        };
        Grid.SetColumn(_steeringButton, 1);
        steerRow.Children.Add(_steeringButton);
        root.Children.Add(steerRow);

        // 2. Invert Steering ON / OFF
        var invertRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        invertRow.Children.Add(new TextBlock
        {
            Text = "Invert Steering",
            FontSize = 13,
            Foreground = _fgLabel,
            VerticalAlignment = VerticalAlignment.Center
        });
        _invertSteeringButton = MakeButton("OFF", 112, 28, _btnBgOff, out _invertSteeringButtonText);
        _invertSteeringButton.Click += (_, _) =>
        {
            if (_updating)
                return;
            bool next = !_invertSteeringState;
            SetToggleVisual(_invertSteeringButton, _invertSteeringButtonText, ref _invertSteeringState, next, mixed: false, onCount: 0, total: 0);
            _onCommand(WheelCommandKind.SetInvertSteering, 0f, next);
        };
        Grid.SetColumn(_invertSteeringButton, 1);
        invertRow.Children.Add(_invertSteeringButton);
        root.Children.Add(invertRow);

        // 3. Power (0% .. 100%)
        root.Children.Add(MakeSliderBlock(
            "Power",
            0, 100, 100, 1,
            out _powerSlider, out _powerValue,
            v => $"{Math.Round(v):0}%",
            v => _onCommand(WheelCommandKind.SetPower, (float)v, false)));

        // 4. Height Offset (-max .. +max m)
        root.Children.Add(MakeSliderBlock(
            "Height Offset",
            -0.5, 0.5, 0, 0.01,
            out _heightSlider, out _heightValue,
            v => $"{v:+0.00;-0.00;0.00} m",
            v => _onCommand(WheelCommandKind.SetHeightOffset, (float)v, false),
            resetValue: 0.0,
            hint: "Negative raises vehicle, positive lowers vehicle"));

        // 5. Strength (0% .. 100%)
        root.Children.Add(MakeSliderBlock(
            "Strength",
            0, 100, 50, 1,
            out _strengthSlider, out _strengthValue,
            v => $"{Math.Round(v):0}%",
            v => _onCommand(WheelCommandKind.SetStrength, (float)v, false)));

        // 6. Max Steer Angle (0° .. 60°)
        root.Children.Add(MakeSliderBlock(
            "Max Steer Angle",
            0, 60, 20, 1,
            out _maxSteerSlider, out _maxSteerValue,
            v => $"{Math.Round(v):0}°",
            v => _onCommand(WheelCommandKind.SetMaxSteerAngle, (float)v, false)));

        // 7. Propulsion Override (-100% .. +100%)
        root.Children.Add(MakeSliderBlock(
            "Propulsion Override",
            -100, 100, 0, 1,
            out _propulsionSlider, out _propulsionValue,
            v => $"{Math.Round(v):+0;-0;0}%",
            v => _onCommand(WheelCommandKind.SetPropulsionOverride, (float)v, false),
            resetValue: 0.0));

        Child = root;
    }

    public void ApplySnapshot(WheelInspectorSnapshot snap, bool force = false)
    {
        if (!force && snap.Version == _lastAppliedVersion)
            return;

        _lastAppliedVersion = snap.Version;
        _updating = true;
        try
        {
            _countLabel.Text = snap.WheelCount <= 1 ? "1 wheel" : $"{snap.WheelCount} wheels";

            SetToggleVisual(_steeringButton, _steeringButtonText, ref _steeringState,
                snap.SteeringEnabled, snap.SteeringMixed, snap.SteeringOnCount, snap.WheelCount);
            SetToggleVisual(_invertSteeringButton, _invertSteeringButtonText, ref _invertSteeringState,
                snap.InvertSteering, snap.InvertSteeringMixed, snap.InvertSteeringOnCount, snap.WheelCount);

            _powerSlider.Value = Math.Clamp(snap.PowerPercent, 0f, 100f);
            _powerValue.Text = $"{Math.Round(_powerSlider.Value):0}%";

            double maxH = Math.Max(0.25, Math.Round(snap.MaxHeightOffsetMeters, 2));
            _heightSlider.Minimum = -maxH;
            _heightSlider.Maximum = maxH;
            _heightSlider.Value = Math.Clamp(snap.HeightOffsetMeters, -maxH, maxH);
            _heightValue.Text = $"{_heightSlider.Value:+0.00;-0.00;0.00} m";

            _strengthSlider.Value = Math.Clamp(snap.StrengthPercent, 0f, 100f);
            _strengthValue.Text = $"{Math.Round(_strengthSlider.Value):0}%";

            _maxSteerSlider.Value = Math.Clamp(snap.MaxSteerAngleDeg, 0f, 60f);
            _maxSteerValue.Text = $"{Math.Round(_maxSteerSlider.Value):0}°";

            _propulsionSlider.Value = Math.Clamp(snap.PropulsionOverridePercent, -100f, 100f);
            _propulsionValue.Text = $"{Math.Round(_propulsionSlider.Value):+0;-0;0}%";
        }
        finally
        {
            _updating = false;
        }
    }

    private void SetToggleVisual(Button button, TextBlock label, ref bool stateField, bool on, bool mixed, int onCount, int total)
    {
        stateField = on;
        if (mixed && total > 1)
        {
            label.Text = $"MIXED ({onCount}/{total})";
            button.Background = _btnBgMixed;
        }
        else if (on)
        {
            label.Text = "ON";
            button.Background = _btnBgOn;
        }
        else
        {
            label.Text = "OFF";
            button.Background = _btnBgOff;
        }
    }

    private StackPanel MakeSliderBlock(
        string label,
        double min,
        double max,
        double initial,
        double step,
        out Slider slider,
        out TextBlock valueText,
        Func<double, string> format,
        Action<double> onChanged,
        double? resetValue = null,
        string? hint = null)
    {
        var block = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var labelRow = new Grid
        {
            ColumnDefinitions = resetValue.HasValue
                ? new ColumnDefinitions("*,Auto,Auto")
                : new ColumnDefinitions("*,Auto"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var lbl = new TextBlock
        {
            Text = label,
            FontSize = 13,
            Foreground = _fgLabel,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(lbl, 0);
        labelRow.Children.Add(lbl);

        var val = new TextBlock
        {
            Text = format(initial),
            FontSize = 13,
            FontWeight = FontWeight.Medium,
            Foreground = _fgValue,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(8, 0, resetValue.HasValue ? 8 : 0, 0)
        };
        Grid.SetColumn(val, 1);
        labelRow.Children.Add(val);

        var sld = new Slider
        {
            Minimum = min,
            Maximum = max,
            Value = initial,
            SmallChange = step,
            LargeChange = step * 10.0,
            TickFrequency = step,
            IsSnapToTickEnabled = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, -2, 0, 0)
        };

        sld.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty)
                return;
            double v = sld.Value;
            val.Text = format(v);
            if (!_updating)
                onChanged(v);
        };

        if (resetValue.HasValue)
        {
            double rv = resetValue.Value;
            var zeroBtn = MakeButton("0", 28, 22, _btnBgOff, out _);
            zeroBtn.Click += (_, _) =>
            {
                if (_updating)
                    return;
                sld.Value = rv;
                val.Text = format(rv);
                onChanged(rv);
            };
            Grid.SetColumn(zeroBtn, 2);
            labelRow.Children.Add(zeroBtn);
        }

        block.Children.Add(labelRow);
        block.Children.Add(sld);

        if (!string.IsNullOrEmpty(hint))
        {
            block.Children.Add(new TextBlock
            {
                Text = hint,
                FontSize = 11,
                Foreground = _fgMuted,
                Margin = new Thickness(0, -3, 0, 0)
            });
        }

        slider = sld;
        valueText = val;
        return block;
    }

    /// <summary>
    /// Creates a compact button with its own FuncControlTemplate so it never inherits
    /// SE2's fixed-size Menu button template.
    /// </summary>
    private Button MakeButton(string text, double width, double height, SolidColorBrush bg, out TextBlock textBlock)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = _btnFg,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        textBlock = tb;

        var borderBrush = _btnBorder;
        var btn = new Button
        {
            Width = width,
            Height = height,
            Background = bg,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            Content = tb,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(4, 0, 4, 0),
            Template = new FuncControlTemplate<Button>((parent, scope) =>
            {
                var presenter = new ContentPresenter
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                presenter.Bind(ContentPresenter.ContentProperty, parent.GetObservable(ContentControl.ContentProperty));

                var bd = new Border
                {
                    CornerRadius = new CornerRadius(3),
                    BorderThickness = new Thickness(1),
                    Child = presenter
                };
                bd.Bind(Border.BackgroundProperty, parent.GetObservable(TemplatedControl.BackgroundProperty));
                bd.Bind(Border.BorderBrushProperty, parent.GetObservable(TemplatedControl.BorderBrushProperty));
                return bd;
            })
        };
        return btn;
    }
}
