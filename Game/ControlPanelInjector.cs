using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.BlockDetails;
using Keen.VRage.Library.Serialization;
using Keen.VRage.Multiplayer.SecureIds;
using Keen.VRage.UI.Shared.ObjectInspector.PropertyElements;
using Keen.VRage.UI.Shared.ObjectInspector.PropertyElements.Interfaces;
using SE2Core;

namespace SE2WheelControls.Game;

/// <summary>
/// Injects <see cref="WheelControlsPanel"/> directly underneath the stock wheel sliders
/// inside the Terminal Control Panel's BlockControlsScreen ScrollViewer.
/// Runs strictly on the Avalonia UI thread; communicates with the server via
/// <see cref="WheelController"/> queues and immutable snapshots.
/// </summary>
internal static class ControlPanelInjector
{
    private static readonly ConditionalWeakTable<TerminalInspectorViewModel, ControlPanelViewModel> InspectorOwners = new();
    private static readonly ConditionalWeakTable<ScrollViewer, WheelControlsPanel> InjectedPanels = new();

    private static FieldInfo? _inspectedBlocksField;

    private static WeakReference<TerminalInspectorViewModel>? _activeInspector;
    private static WeakReference<WheelControlsPanel>? _activePanel;
    private static EntityId[] _currentEntityIds = Array.Empty<EntityId>();
    private static DispatcherTimer? _pollTimer;
    private static bool _loggedAttach;

    public static void Declare(Feature f)
    {
        _inspectedBlocksField = f.NeedField(typeof(ControlPanelViewModel), "_inspectedBlocks");

        f.Postfix(typeof(ControlPanelViewModel), ".ctor", typeof(ControlPanelInjector), nameof(ControlPanelCtorPostfix), allOverloads: true);
        f.Postfix(typeof(TerminalInspectorViewModel), "Show", typeof(ControlPanelInjector), nameof(InspectorShowPostfix),
            args: new[] { typeof(string), typeof(List<IAccessible>) });
        f.Postfix(typeof(TerminalInspectorViewModel), "Clear", typeof(ControlPanelInjector), nameof(InspectorClearPostfix));
    }

    private static void ControlPanelCtorPostfix(ControlPanelViewModel __instance)
    {
        if (__instance?.Inspector != null)
            InspectorOwners.AddOrUpdate(__instance.Inspector, __instance);
    }

    private static void InspectorClearPostfix(TerminalInspectorViewModel __instance)
    {
        if (_activeInspector != null && _activeInspector.TryGetTarget(out var current) && ReferenceEquals(current, __instance))
        {
            HideActivePanel();
        }
    }

    private static void InspectorShowPostfix(TerminalInspectorViewModel __instance, List<IAccessible> inspectables)
    {
        bool hasWheel = false;
        if (inspectables != null)
        {
            for (int i = 0; i < inspectables.Count; i++)
            {
                if (inspectables[i] is WheelBlockDetailModel)
                {
                    hasWheel = true;
                    break;
                }
            }
        }

        if (!hasWheel)
        {
            HideActivePanel();
            return;
        }

        EntityId[] ids = ExtractSelectedEntityIds(__instance);
        if (ids.Length == 0)
        {
            HideActivePanel();
            return;
        }

        _activeInspector = new WeakReference<TerminalInspectorViewModel>(__instance);
        _currentEntityIds = ids;
        WheelController.SetWatchedEntities(ids);

        if (!TryAttachAndShow(__instance))
        {
            // First time the terminal opens, the visual tree may attach after Show() returns.
            Dispatcher.UIThread.Post(() => Hooks.ControlPanelUi.Run(() =>
            {
                if (_activeInspector != null &&
                    _activeInspector.TryGetTarget(out var active) &&
                    ReferenceEquals(active, __instance) &&
                    _currentEntityIds.Length > 0)
                {
                    TryAttachAndShow(__instance);
                }
            }), DispatcherPriority.Loaded);
        }
    }

    private static void HideStockWheelElements(TerminalInspectorViewModel inspector)
    {
        var elements = inspector.PropertyElements;
        if (elements == null)
            return;

        for (int i = elements.Count - 1; i >= 0; i--)
        {
            PropertyElement elem = elements[i];
            if (elem is IValuePropertyElement vpe &&
                vpe.Member.MemberInfo?.DeclaringType is Type dt &&
                typeof(WheelBlockDetailModel).IsAssignableFrom(dt))
            {
                elem.ShowInInspector = false;
                elements.RemoveAt(i);
                elem.Dispose();
            }
        }
    }

    private static bool TryAttachAndShow(TerminalInspectorViewModel inspector)
    {
        WheelControlsPanel? panel = FindOrCreatePanel(inspector);
        if (panel == null)
            return false;

        // Only hide the stock SE2 wheel sliders (Damping, Stiffness, Acceleration) once our panel is attached.
        HideStockWheelElements(inspector);

        _activePanel = new WeakReference<WheelControlsPanel>(panel);
        panel.IsVisible = true;

        var snap = WheelController.LatestSnapshot;
        if (snap != null)
            panel.ApplySnapshot(snap, force: true);

        EnsurePollTimerRunning();
        return true;
    }

    private static void HideActivePanel()
    {
        _currentEntityIds = Array.Empty<EntityId>();
        WheelController.SetWatchedEntities(Array.Empty<EntityId>());
        StopPollTimer();

        if (_activePanel != null && _activePanel.TryGetTarget(out var panel))
            panel.IsVisible = false;
    }

    private static EntityId[] ExtractSelectedEntityIds(TerminalInspectorViewModel inspector)
    {
        if (_inspectedBlocksField == null)
            return Array.Empty<EntityId>();

        if (!InspectorOwners.TryGetValue(inspector, out ControlPanelViewModel? cpvm))
            return Array.Empty<EntityId>();

        if (_inspectedBlocksField.GetValue(cpvm) is not List<ControlPanelEntityViewModel> blocks || blocks.Count == 0)
            return Array.Empty<EntityId>();

        var ids = new EntityId[blocks.Count];
        for (int i = 0; i < blocks.Count; i++)
            ids[i] = blocks[i].Model.EntityId;
        return ids;
    }

    private static WheelControlsPanel? FindOrCreatePanel(TerminalInspectorViewModel inspector)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return null;

        Window? mainWindow = desktop.MainWindow;
        if (mainWindow == null)
            return null;

        // Locate the ScrollViewer inside BlockControlsScreen whose descendant ItemsControl binds to inspector.PropertyElements.
        // Note: Other plugins (e.g. SE2Sorter, SE2MiningScout) may have already wrapped sv.Content in a StackPanel!
        ScrollViewer? targetScroll = null;
        foreach (Visual v in mainWindow.GetVisualDescendants())
        {
            if (v is Control ctrl && ReferenceEquals(ctrl.DataContext, inspector))
            {
                foreach (Visual child in ctrl.GetVisualDescendants())
                {
                    if (child is ScrollViewer sv)
                    {
                        if (InjectedPanels.TryGetValue(sv, out var existing))
                            return existing;

                        if (ContainsInspectorItemsControl(sv, inspector))
                        {
                            targetScroll = sv;
                            break;
                        }
                    }
                }
                if (targetScroll != null)
                    break;
            }
        }

        if (targetScroll == null || targetScroll.Content is not Control existingContent)
            return null;

        var panel = new WheelControlsPanel(OnPanelCommand);

        // If another plugin already wrapped the ScrollViewer content in a StackPanel, append cleanly into it;
        // otherwise wrap the existing content + our panel in a vertical StackPanel.
        if (existingContent is StackPanel existingStack && existingStack.Orientation == Orientation.Vertical)
        {
            existingStack.Children.Add(panel);
        }
        else
        {
            targetScroll.Content = null;
            var wrapper = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            wrapper.Children.Add(existingContent);
            wrapper.Children.Add(panel);
            targetScroll.Content = wrapper;
        }

        InjectedPanels.AddOrUpdate(targetScroll, panel);

        if (!_loggedAttach)
        {
            _loggedAttach = true;
            Log.Write("WheelControlsPanel injected into Terminal Control Panel.");
        }

        return panel;
    }

    private static bool ContainsInspectorItemsControl(ScrollViewer sv, TerminalInspectorViewModel inspector)
    {
        if (sv.Content is ItemsControl directIc && ReferenceEquals(directIc.ItemsSource, inspector.PropertyElements))
            return true;

        if (sv.Content is Panel contentPanel)
        {
            foreach (Control child in contentPanel.Children)
            {
                if (child is ItemsControl ic && ReferenceEquals(ic.ItemsSource, inspector.PropertyElements))
                    return true;
            }
        }

        foreach (Visual desc in sv.GetVisualDescendants())
        {
            if (desc is ItemsControl ic && ReferenceEquals(ic.ItemsSource, inspector.PropertyElements))
                return true;
        }

        return false;
    }

    private static void OnPanelCommand(WheelCommandKind kind, float floatValue, bool boolValue)
    {
        Hooks.ControlPanelUi.Run(() =>
        {
            EntityId[] ids = _currentEntityIds;
            if (ids.Length == 0)
                return;

            WheelController.EnqueueCommand(new ServerWheelCommand(ids, kind, floatValue, boolValue));
        });
    }

    private static void EnsurePollTimerRunning()
    {
        if (_pollTimer == null)
        {
            _pollTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            _pollTimer.Tick += (_, _) => Hooks.ControlPanelUi.Run(PollSnapshot);
        }
        if (!_pollTimer.IsEnabled)
            _pollTimer.Start();
    }

    private static void StopPollTimer()
    {
        if (_pollTimer != null && _pollTimer.IsEnabled)
            _pollTimer.Stop();
    }

    private static void PollSnapshot()
    {
        if (_activePanel == null || !_activePanel.TryGetTarget(out var panel) || !panel.IsVisible || panel.GetVisualRoot() == null)
        {
            HideActivePanel();
            return;
        }

        WheelInspectorSnapshot? snap = WheelController.LatestSnapshot;
        if (snap != null)
            panel.ApplySnapshot(snap);
    }

    public static void Shutdown()
    {
        try
        {
            WheelController.SetWatchedEntities(Array.Empty<EntityId>());
            if (_pollTimer != null)
            {
                Dispatcher.UIThread.Post(StopPollTimer);
            }
        }
        catch
        {
        }
    }
}
