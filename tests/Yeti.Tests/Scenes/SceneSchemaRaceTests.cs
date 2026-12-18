using Yeti.Scenes;

namespace Yeti.Tests.Authoring;

[SceneName("m17.schema-race")]
public struct M17SchemaRace : IComponent { public int N; }

/// <summary>Drops this assembly's scene registrations (process-wide), so it runs alone.</summary>
[CollectionDefinition(nameof(SceneSchemaCollection), DisableParallelization = true)]
public sealed class SceneSchemaCollection;

/// <summary>The process-wide component registry under parallel Apps.</summary>
[Collection(nameof(SceneSchemaCollection))]
public class SceneSchemaRaceTests
{
    [Fact]
    public void A_name_lookup_finds_a_type_another_thread_is_registering()
    {
        // ForType caches a type's metadata, then takes the lock to register its name. A Find that scans assemblies in
        // between (on another App's thread) must still find it, rather than skip the cached type and report the name as
        // unknown (which dropped "Yeti.Name" from scenes loaded while other tests ran).
        var assembly = typeof(M17SchemaRace).Assembly;
        GameTypes.Forget(assembly);
        try
        {
            Assert.NotNull(SceneSchema.MetaOf(typeof(M17SchemaRace))); // ForType's first step, on "another thread"
            var found = SceneSchema.Find("m17.schema-race");
            Assert.NotNull(found);
            Assert.Equal(typeof(M17SchemaRace), found.Type);
        }
        finally
        {
            GameTypes.Forget(assembly);
            SceneSchema.ForType(typeof(M17SchemaRace)); // re-register for whatever runs next
        }
    }
}
