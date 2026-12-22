using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M24 A8: clip and bone names are whole (the importers cut them to 31 bytes before), and a name cut to 31 as older
/// scenes, graphs and event tables saved it still finds the clip or bone it begins.
/// </summary>
public sealed class AnimationNameTests
{
    private const string Long = "CharacterArmature|Idle_Gun_Pointing";
    private static readonly string Cut = Long[..31]; // "CharacterArmature|Idle_Gun_Poin"

    [Fact]
    public void A_clip_is_found_by_its_whole_name_and_by_its_old_cut_name()
    {
        var clips = new AnimationClipsAsset { Count = 3, Names = ["Idle", "CharacterArmature|Idle_Gun", Long] };
        Assert.Equal(2, clips.Find(Long));
        Assert.Equal(2, clips.Find(Cut));
        Assert.Equal(2, clips.Find(Cut.ToUpperInvariant()));
        Assert.Equal(1, clips.Find("CharacterArmature|Idle_Gun"));
        Assert.Equal(-1, clips.Find("CharacterArmature|Idle_Gu")); // shorter than the old cut: not a cut name
        Assert.Equal(0, clips.Find(null));
    }

    [Fact]
    public void An_exact_name_wins_over_a_longer_name_it_begins()
    {
        var clips = new AnimationClipsAsset { Count = 2, Names = [Long, Cut] };
        Assert.Equal(1, clips.Find(Cut));
    }

    [Fact]
    public void A_bone_is_found_by_its_old_cut_name()
    {
        string[] bones = ["Root", "mixamorig:LeftHandThumb1_with_a_long_suffix"];
        Assert.Equal(1, PoseMath.Find(bones, bones[1]));
        Assert.Equal(1, PoseMath.Find(bones, bones[1][..31]));
        Assert.Equal(-1, PoseMath.Find(bones, "mixamorig"));
    }
}
