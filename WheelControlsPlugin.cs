using Keen.VRage.Core;
using Keen.VRage.Core.Plugins;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2WheelControls;

/// <summary>
/// SE2 prototype: WheelControls.
///
/// Brings Space Engineers 1 wheel suspension settings into Space Engineers 2's Terminal Control Panel:
/// Steering (ON/OFF with automatic rear-axle counter-steering), Power (0-100%), Height Offset
/// (live Havok suspension pivot offset in meters), Strength (0-100% synced with suspension stiffness),
/// Max Steer Angle (0-60 deg), and Propulsion Override (-100% to +100% cruise drive).
///
/// Load: SpaceEngineers2.exe "-plugins:C:\path\to\SE2WheelControls.dll"
/// Log:  %APPDATA%\SpaceEngineers2\WheelControls\WheelControls_*.log
/// </summary>
public class WheelControlsPlugin : IPlugin, IDisposable
{
    private readonly Timer _timer;
    private bool _installed;
    private int _tickQueued;
    private volatile bool _disposed;

    public WheelControlsPlugin(PluginHost host)
    {
        Log.Init("WheelControls");
        Log.Write("Plugin loaded.");
        _timer = new Timer(_ => Pump(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
    }

    private void Pump()
    {
        try
        {
            if (!_disposed && VRageCore.HasValue)
            {
                if (!_installed)
                {
                    _installed = true;
                    try { Feature.InstallAll(new HarmonyLib.Harmony("se2.wheelcontrols")); }
                    catch (Exception ex) { Log.Write($"Install failed: {ex}"); }
                }

                if (Interlocked.CompareExchange(ref _tickQueued, 1, 0) == 0)
                {
                    Singleton<VRageCore>.Instance.UpdateQueue.Enqueue(() =>
                    {
                        Interlocked.Exchange(ref _tickQueued, 0);
                        if (_disposed)
                            return;
                        try { Sessions.Refresh(); }
                        catch (Exception ex) { Log.Write($"Session refresh failed: {ex.Message}"); }
                        global::SE2WheelControls.Game.Hooks.Tick();
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Pump error: {ex.Message}");
        }
        Log.Flush();
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        global::SE2WheelControls.Game.Hooks.Shutdown();
        Log.Close();
    }
}
