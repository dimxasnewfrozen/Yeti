using System.Text.Json;
using System.Xml.Linq;

namespace Yeti.Editor.Tests;

/// <summary>
/// The templates take <c>--YetiSource</c> and <c>--YetiVersion</c> literally: they reach <c>Directory.Build.props</c>
/// XML-encoded and MSBuild-escaped (templates/README.md "Parameters"), so a path with <c>&amp; ; $(x) % @ ' * ?</c> neither
/// breaks the XML nor expands as MSBuild syntax. Runs <c>dotnet new</c> from a private template hive, as the hub does.
/// </summary>
public sealed class TemplateTests
{
    public static TheoryData<string> Templates => new() { "yeti-2d", "yeti-3d", "yeti-net" };

    [Theory]
    [MemberData(nameof(Templates))]
    public void Template_parameters_are_taken_literally(string template)
    {
        using var dir = new TempDir();
        var hive = dir["hive"];
        var timeout = TimeSpan.FromMinutes(3);
        var install = Run.Dotnet(dir.Path, timeout, ["new", "install", Path.Combine(Repo.Root, "templates", "content"), "--force", "--debug:custom-hive", hive]);
        Assert.True(install.ExitCode == 0, install.ToString());

        // Every character the escaping handles, plus XML's own.
        const string source = "/opt/a&b;c/$(MSBuildProjectDirectory)/%41/@(Compile)/it's/*?/<x>/src";
        const string version = "1.0.0-a;b$(V)%25@x";
        var game = dir["Esc"];
        var create = Run.Dotnet(dir.Path, timeout, ["new", template, "-n", "Esc", "-o", game, "--YetiSource", source, "--YetiVersion", version, "--debug:custom-hive", hive]);
        Assert.True(create.ExitCode == 0, create.ToString());

        var props = Path.Combine(game, "Directory.Build.props");
        XDocument.Load(props); // well-formed XML
        // Both engine modes stay in the generated files, so switching later is one edit of YetiSource (templates/README.md).
        // dotnet new would otherwise evaluate the Conditions that name a template symbol and keep one branch only.
        var targets = File.ReadAllText(Path.Combine(game, "Directory.Build.targets"));
        Assert.Contains("Condition=\"'$(YetiSource)' == ''\"", targets);
        Assert.Contains("Condition=\"'$(YetiSource)' != ''\"", targets);
        Assert.Contains("Exists('$(YetiSource)/Yeti.Build/build/Yeti.Build.props')", File.ReadAllText(props));

        var eval = Run.Dotnet(game, timeout, ["msbuild", Path.Combine(game, "Esc.Client", "Esc.Client.csproj"), "-getProperty:YetiSource", "-getProperty:YetiVersion", "-nologo"]);
        Assert.True(eval.ExitCode == 0, eval.ToString());
        var json = eval.Output[eval.Output.IndexOf('{')..];
        var properties = JsonDocument.Parse(json).RootElement.GetProperty("Properties");
        Assert.Equal(source, properties.GetProperty("YetiSource").GetString());
        Assert.Equal(version, properties.GetProperty("YetiVersion").GetString());
    }
}
