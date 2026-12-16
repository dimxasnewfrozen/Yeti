namespace Yeti.Tests;

public class ResourcesTests
{
    private sealed class Thing { }

    [Fact]
    public void Get_missing_resource_throws_with_type_name()
    {
        var ex = Assert.Throws<KeyNotFoundException>(() => new Resources().Get<Thing>());
        Assert.Contains(nameof(Thing), ex.Message);
    }

    [Fact]
    public void GetOrInsert_creates_once()
    {
        var res = new Resources();
        var a = res.GetOrInsert(() => new Thing());
        var b = res.GetOrInsert(() => new Thing());
        Assert.Same(a, b);
    }

    [Fact]
    public void App_registers_core_resources()
    {
        var app = new App();
        Assert.Same(app.Time, app.Resources.Get<Time>());
        Assert.Same(app.World, app.Resources.Get<Friflo.Engine.ECS.EntityStore>());
    }
}
