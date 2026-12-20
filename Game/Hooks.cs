using SE2Core;

namespace SE2WheelControls.Game;

/// <summary>
/// Declares the plugin's features and wires all game hooks through SE2Core's check-then-patch pipeline.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature WheelSimulation = null!;
    public static Feature ControlPanelUi = null!;
    public static Feature BuildVisionUi = null!;

    public static void Declare()
    {
        WheelSimulation = Feature.Define("Wheel physics & SE1 settings", WheelController.Declare);
        ControlPanelUi = Feature.Define("Control Panel wheel controls UI", ControlPanelInjector.Declare, WheelSimulation);
        BuildVisionUi = Feature.Define("Build Vision wheel controls", BuildVisionBridge.Declare, WheelSimulation);
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick()
    {
        WheelController.TickPersistence(Sessions.Server != null);
    }

    public static void Shutdown()
    {
        ControlPanelInjector.Shutdown();
        WheelController.Shutdown();
    }
}
