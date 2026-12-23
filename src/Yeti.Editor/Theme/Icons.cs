namespace Yeti.Editor;

/// <summary>The Font Awesome 6 Free Solid characters the editor uses, merged into its text font (<see cref="UiScaling"/>).</summary>
internal static class Icons
{
    public const string
        Play = "\uf04b", Pause = "\uf04c", Stop = "\uf04d", Step = "\uf051",
        Move = "\uf047", Rotate = "\uf2f1", Scale = "\uf424", Snap = "\uf076",
        Search = "\uf002", Add = "\uf067", Remove = "\uf00d", Delete = "\uf1f8", Copy = "\uf24d", AddChild = "\uf0fe",
        Up = "\uf077", Down = "\uf078", Right = "\uf054",
        Refresh = "\uf021", Revert = "\uf0e2", Material = "\uf53f", Differs = "\uf040", Save = "\uf0c7", Menu = "\uf0c9", Tiles = "\uf00a", List = "\uf03a",
        Link = "\uf0c1", Runtime = "\uf121", Lock = "\uf023", Error = "\uf06a", Warning = "\uf071", Keep = "\uf08d",
        Gamepad = "\uf11b", Server = "\uf233", More = "\uf141", Import = "\uf56f", Open = "\uf08e",
        // kinds of objects and files
        Entity = "\uf1b2", Component = "\uf12e", Prefab = "\uf466", Scene = "\uf5fd", Folder = "\uf07b", File = "\uf15b",
        Sun = "\uf185", Light = "\uf0eb", Fire = "\uf06d", Clock = "\uf017", Cloud = "\uf0c2", Settings = "\uf1de",
        Mountain = "\uf6fc", Tree = "\uf1bb", Sound = "\uf028", Music = "\uf001", Ear = "\uf025",
        Camera = "\uf03d", Image = "\uf03e", Text = "\uf031", Interface = "\uf2d0", Map = "\uf279", Grid = "\uf84c",
        Person = "\uf183", Animation = "\uf70c", Eye = "\uf06e", Route = "\uf4d7", Script = "\uf121",
        Physics = "\uf5cd", Shape = "\uf5ee", Joint = "\uf0c1", Combat = "\uf05b", Hand = "\uf256", Effect = "\ue2ca",
        Mirror = "\uf042", Trail = "\uf773", Transform = "\uf0b2", Data = "\uf1c0", Code = "\uf1c9", Font = "\uf031",
        Network = "\uf6ff", Streaming = "\uf0ac";

    /// <summary>The icons the title font has too, at <see cref="EditorTheme.LargeIconSize"/>: those of asset tiles and the hub.</summary>
    public const string Large = Material + Folder + File + Scene + Prefab + Data + Image + Map + Entity + Music + Font + Code + Mountain + Route + Tree + Gamepad;
}
