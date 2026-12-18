using DotRecast.Core.Numerics;
using DotRecast.Detour;

namespace Yeti.Navigation.Internal;

/// <summary>Adapts a <see cref="NavQueryFilter"/> to Detour; one per query owner, retargeted per query (no allocation).</summary>
internal sealed class DtFilter : IDtQueryFilter
{
    private static readonly NavQueryFilter Default = new();
    private NavQueryFilter _filter = Default;

    public DtFilter Use(NavQueryFilter? filter)
    {
        _filter = filter ?? Default;
        return this;
    }

    public bool PassFilter(long refs, DtMeshTile tile, DtPoly poly) =>
        (poly.flags & _filter.IncludeFlags) != 0 && (poly.flags & _filter.ExcludeFlags) == 0;

    public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile,
        DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly) =>
        RcVec3f.Distance(pa, pb) * _filter.AreaCosts[curPoly.GetArea() & 63];
}
