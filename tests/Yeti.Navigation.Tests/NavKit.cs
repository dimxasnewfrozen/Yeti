using System.Numerics;
using Yeti.Navigation;

namespace Yeti.Navigation.Tests;

/// <summary>Small test levels (meters, +Y up; floors have their top at y = 0).</summary>
internal static class NavKit
{
    public static Matrix4x4 At(float x, float y, float z) => Matrix4x4.CreateTranslation(x, y, z);

    /// <summary>A floor box with its top at <paramref name="top"/>, spanning x0..x1, z0..z1.</summary>
    public static void Floor(NavGeometry g, float x0, float x1, float z0, float z1, float top = 0)
    {
        g.AddBox(new Vector3(x1 - x0, 0.2f, z1 - z0), At((x0 + x1) / 2, top - 0.1f, (z0 + z1) / 2));
    }

    /// <summary>
    /// 20×20 m floor with a wall along x = 0 from z = -10 to z = 6 (a gap at z 6..10), plus an unconnected 4×4 island
    /// at x = 30.
    /// </summary>
    public static NavGeometry WallLevel()
    {
        var g = new NavGeometry();
        Floor(g, -10, 10, -10, 10);
        g.AddBox(new Vector3(1, 2, 16), At(0, 1, -2));
        Floor(g, 28, 32, -2, 2);
        return g;
    }

    /// <summary>An open 20×20 m floor.</summary>
    public static NavGeometry OpenFloor()
    {
        var g = new NavGeometry();
        Floor(g, -10, 10, -10, 10);
        return g;
    }

    /// <summary>A ramp quad from (x0, 0) up to (x1, rise), 4 m wide, facing up.</summary>
    public static void Ramp(NavGeometry g, float x0, float x1, float rise)
    {
        ReadOnlySpan<Vector3> v = [new(x0, 0, -2), new(x1, rise, -2), new(x1, rise, 2), new(x0, 0, 2)];
        ReadOnlySpan<int> i = [0, 3, 2, 0, 2, 1];
        g.AddTriangles(v, i);
    }

    public static NavMesh3D Mesh(NavGeometry g, NavMeshSettings? settings = null)
    {
        var mesh = new NavMesh3D(settings);
        mesh.Bake(g);
        return mesh;
    }

    public static float Length(ReadOnlySpan<Vector3> corners)
    {
        var l = 0f;
        for (var i = 1; i < corners.Length; i++) l += Vector3.Distance(corners[i - 1], corners[i]);
        return l;
    }

    /// <summary>Waits up to 30 s for a background task; throws like Task.Wait if it failed or was cancelled.</summary>
    public static bool Wait(Task task) => task.Wait(30_000, TestContext.Current.CancellationToken);

    public static float HorizontalDistance(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));
}
