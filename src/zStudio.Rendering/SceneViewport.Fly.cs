using System.Numerics;
using System.Windows.Media.Media3D;
using zStudio.Core;
using zStudio.Rendering.Direct3D;

namespace zStudio.Rendering;

public sealed partial class SceneViewport
{
    private Vector3D flyMovement;
    private TimeSpan? flyFrameTime;
    private bool flySpeedInitialized;
    private bool savedFlyInertia, savedFlyPan, savedFlyRotate, savedFlyZoom;
    public bool IsFlyActive { get; private set; }
    public double FlySpeed { get; private set; } = 100;
    public event Action? FlyStateChanged;
    private string? flyMapPath;
    private FlyWorldVisibility? flyWorld;
    public bool HasFlyWorld => flyWorld.HasValue;
    public float? FlyFarDistance => flyWorld is { Far: > 0 } world ? world.Far : null;
    public bool FlyDrawDistance { get; private set; } = true;
    public bool FlyFog { get; private set; } = true;

    /// <summary>Resolve the opening mission camera and its linked world from the evaluated map.</summary>
    internal void ConfigureFlyWorld(GameScene scene)
    {
        flyWorld = null;
        var camera = scene.Nodes.LastOrDefault(n => n.Class == "camera" && n.Name == "camera1");
        int index = camera?.Data.Int("world_index", -1) ?? -1;
        if ((uint)index >= scene.Nodes.Count || scene.Nodes[index].Class != "world") return;
        var data = scene.Nodes[index].Data;
        var range = data["fog_range"]; var altitude = data["fog_altitude"]; var color = data["fog_color"];
        float far = camera!.Data.Float("clip_far");
        // The saved altitude pair stores the high endpoint first.
        flyWorld = new(float.IsFinite(far) && far > 0 ? far : 0,
            new(range.Float("min"), range.Float("max"), altitude.Float("min"), altitude.Float("max")),
            new(color.Float("r"), color.Float("g"), color.Float("b"), data.Int("fog_type") == 0 ? 0 : 1));
    }

    public void SetFlyVisibility(bool drawDistance, bool fog)
    {
        FlyDrawDistance = drawDistance; FlyFog = fog;
        UpdateFlyVisibility();
        FlyStateChanged?.Invoke();
    }

    private void UpdateFlyVisibility()
    {
        view.FlyWorld = IsFlyActive && flyWorld is { } world
            ? world with { Far = FlyDrawDistance ? world.Far : 0, FogColor = FlyFog ? world.FogColor : Vector4.Zero }
            : default;
        view.InvalidateRender();
    }

    /// <summary>Checks editing conflicts without changing focus, input capture or scene state.</summary>
    public bool CanStartFly(out string? error)
    {
        if (IsZmapView) { error = "Finish ZMAP editing before starting Fly camera."; return false; }
        if (HasModelPlacement) { error = "Place or cancel the pending object before entering Fly."; return false; }
        error = AiPathEditingNetwork != null || HasParachutePreview || IsParachutePointerMoving
            ? "Finish AI path or drop-window editing before starting Fly camera." : null;
        return error == null;
    }

    public void SetFly(bool enabled)
    {
        if (IsFlyActive == enabled) return;
        if (enabled && !CanStartFly(out string? error))
            throw new InvalidOperationException(error);
        CancelPickupDrag(); CancelActivationRadiusDrag(); SetPickupHover(false);
        StopNavigationMotion();
        rotationVelocity = default; rotationPoint = null; flyMovement = default; flyFrameTime = null;
        if (enabled)
        {
            DisengageWorldAnimationCamera();
            ManualNavigationStarting?.Invoke();
            ZonePaintActive = false;
            RestoreView(UprightPose(CaptureView() with { Projection = "perspective", OrthographicWidth = null }));
            if (!flySpeedInitialized)
            {
                FlySpeed = FlyCameraMotion.InitialSpeed((sceneMax - sceneMin).Length());
                flySpeedInitialized = true;
            }
            savedFlyInertia = navigationInertia; savedFlyPan = panEnabled; savedFlyRotate = rotationEnabled; savedFlyZoom = zoomEnabled;
            navigationInertia = panEnabled = rotationEnabled = zoomEnabled = false;
        }
        else
        {
            navigationInertia = savedFlyInertia; panEnabled = savedFlyPan; rotationEnabled = savedFlyRotate; zoomEnabled = savedFlyZoom;
            orbitPivot = null; navigationReferenceDistance = null;
        }
        IsFlyActive = enabled;
        UpdateFlyVisibility();
        if (!enabled) RefreshTerrainBrushCursor();
        walkAroundCamera = enabled;
        RebuildActivationRadii(); // The handle hides in Fly.
        cameraPoseDirty = true; view.InvalidateRender(); FlyStateChanged?.Invoke();
    }

    /// <summary>Signed right/up/forward input; speed is normalized for combined axes.</summary>
    public void SetFlyMovement(int right, int up, int forward)
    {
        if (!IsFlyActive) return;
        var next = new Vector3D(Math.Sign(right), Math.Sign(up), Math.Sign(forward));
        if (flyMovement == next) return;
        // The first held key must not inherit time spent idle.
        if (flyMovement.LengthSquared == 0) flyFrameTime = null;
        flyMovement = next; view.InvalidateRender();
    }

    public void LookFlyBy(double horizontal, double vertical)
    {
        if (!IsFlyActive || view.Camera is not PerspectiveRenderCamera camera) return;
        camera.LookDirection = FlyCameraMotion.Look(camera.LookDirection, horizontal, vertical);
        cameraPoseDirty = true; view.InvalidateRender();
    }

    public void AdjustFlySpeed(int wheelDelta)
    {
        if (!IsFlyActive || wheelDelta == 0) return;
        FlySpeed = FlyCameraMotion.AdjustSpeed(FlySpeed, wheelDelta); FlyStateChanged?.Invoke();
    }

    private void PrepareFlyFrame(TimeSpan timestamp)
    {
        if (!IsFlyActive || view.Camera is not PerspectiveRenderCamera camera) return;
        double seconds = flyFrameTime is { } previous ? (timestamp - previous).TotalSeconds : 0;
        flyFrameTime = timestamp;
        if (flyMovement.LengthSquared == 0) return;
        camera.Position += FlyCameraMotion.Displacement(camera.LookDirection, flyMovement, FlySpeed, seconds);
        cameraPoseDirty = true; view.InvalidateRender();
    }

    // Restoring the exact current pose clears the inertia and pending orbit state.
    private void StopNavigationMotion() => RestoreView(CaptureView());
}
