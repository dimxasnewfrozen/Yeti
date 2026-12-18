using Yeti.Animation;
using Yeti.Testing;

namespace Yeti.Tests.Animation;

/// <summary>M17 (D-057): the headless animation parameters component, its helpers and its scene round trip.</summary>
public class AnimationParametersTests
{
    [Fact]
    public void Values_are_set_by_name_and_read_back_as_any_type()
    {
        var p = new AnimationParameters();
        p.SetFloat("speed", 2.5f);
        p.SetInt("weapon", 3);
        p.SetBool("grounded", true);
        Assert.Equal(3, p.Count);
        Assert.Equal(2.5f, p.GetFloat("speed"));
        Assert.Equal(2, p.GetInt("speed"));
        Assert.Equal(3f, p.GetFloat("weapon"));
        Assert.True(p.GetBool("grounded"));
        Assert.Equal(0f, p.GetFloat("missing"));
        Assert.False(p.GetBool("missing"));
        Assert.True(p.TryGet("weapon", out var weapon));
        Assert.Equal(AnimationParameterType.Int, weapon.Type);
        Assert.Equal(-1, p.Find("Speed")); // names are exact

        p.SetBool("speed", false); // another type retypes and resets it
        Assert.Equal(AnimationParameterType.Bool, p.Slot(p.Find("speed")).Type);
        Assert.Equal(0f, p.GetFloat("speed"));
        Assert.True(p.Remove("weapon"));
        Assert.False(p.Contains("weapon"));
        Assert.Equal(2, p.Count);
    }

    [Fact]
    public void It_holds_sixteen_parameters_and_says_so_when_full()
    {
        var p = new AnimationParameters();
        for (var i = 0; i < AnimationParameters.Capacity; i++) p.SetFloat($"p{i}", i);
        var e = Assert.Throws<InvalidOperationException>(() => p.SetFloat("one-more", 1));
        Assert.Contains("16", e.Message);
        p.SetFloat("p3", 30); // existing names still work
        Assert.Equal(30f, p.GetFloat("p3"));
        p.Remove("p7");
        p.SetFloat("one-more", 1); // a freed slot is reused
        Assert.Equal(7, p.Find("one-more"));
        Assert.Throws<ArgumentOutOfRangeException>(() => p[16]);
        Assert.Throws<ArgumentException>(() => p.SetFloat("", 1));
    }

    [Fact]
    public void Triggers_count_up_and_reset_marks_them_cancelled()
    {
        var p = new AnimationParameters();
        p.SetTrigger("jump");
        p.SetTrigger("jump");
        var slot = p.Slot(p.Find("jump"));
        Assert.Equal((AnimationParameterType.Trigger, 2, 0), (slot.Type, slot.Int, slot.Cancelled));
        p.ResetTrigger("jump");
        Assert.Equal(2, p.Slot(p.Find("jump")).Cancelled);
        p.ResetTrigger("nothing"); // no-op
        p.SetTrigger("jump");
        Assert.Equal(3, p.Slot(p.Find("jump")).Int);
    }

    [Fact]
    public void Entity_helpers_add_the_component_when_missing()
    {
        using var test = TestApp.Create();
        var e = test.World.CreateEntity();
        e.SetAnimationFloat("speed", 4f);
        e.SetAnimationBool("grounded", true);
        e.SetAnimationInt("stance", 2);
        e.SetAnimationTrigger("jump");
        e.ResetAnimationTrigger("jump");
        ref var p = ref e.Get<AnimationParameters>();
        Assert.Equal(4f, p.GetFloat("speed"));
        Assert.Equal(2, p.GetInt("stance"));
        Assert.Equal(4, p.Count);
        test.World.CreateEntity().ResetAnimationTrigger("jump"); // nothing to reset: doesn't add the component
    }

    [Fact]
    public void Parameters_round_trip_through_a_scene_and_empty_slots_are_left_out()
    {
        using var test = TestApp.Create();
        var e = test.World.CreateEntity(new Name("Robot"));
        e.SetAnimationFloat("speed", 1.5f);
        e.SetAnimationBool("grounded", true);
        e.SetAnimationTrigger("jump");
        e.Get<AnimationParameters>().Remove("grounded"); // leaves a hole at slot 1
        e.SetAnimationInt("stance", -2);

        var json = test.SaveScene("p.scene.json", null, e);
        Assert.Contains("yeti.animation-parameters", json);
        Assert.DoesNotContain("\"P15\"", json);
        var copy = test.Spawn(test.Scenes.Load("p.scene.json", fresh: true));
        var p = copy.Get<AnimationParameters>();
        Assert.Equal(1.5f, p.GetFloat("speed"));
        Assert.Equal(-2, p.GetInt("stance"));
        Assert.Equal(1, p.Slot(p.Find("jump")).Int);
        Assert.Equal(AnimationParameterType.Trigger, p.Slot(p.Find("jump")).Type);
        Assert.Equal(e.Get<AnimationParameters>().Find("stance"), p.Find("stance")); // same slots
    }
}
