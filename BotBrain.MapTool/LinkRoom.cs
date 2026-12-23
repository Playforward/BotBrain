using DotRecast.Detour;

namespace BotBrain.MapTool;

/// <summary>
/// Room in the mesh's tiles for links that land in the next tile. DotRecast's builder only counts a link's ends that lie
/// in the link's own tile, and then runs past the end of its table joining the others (IndexOutOfRange in
/// ConnectExtOffMeshLinks), so until 2026-12-23 every drop, jump and ladder over a tile's edge was left out. The count
/// is in the tile's header, which the package keeps, so a mesh made with room reads back with it.
/// </summary>
internal static class LinkRoom
{
    /// <summary>The side the builder gives a link that lands in its own tile.</summary>
    private const int OwnTile = 0xff;

    /// <summary>Makes the room, and says how many links cross from tile to tile.</summary>
    public static int Make(IReadOnlyList<DtMeshData> tiles)
    {
        int crossing = 0, back = 0;
        foreach (DtMeshData tile in tiles)
        {
            int own = 0;
            foreach (DtOffMeshConnection link in tile.offMeshCons ?? [])
            {
                if (link is null || link.side == OwnTile)
                    continue;
                own++;
                if ((link.flags & DtDetour.DT_OFFMESH_CON_BIDIR) != 0)
                    back++; // the way back starts in the other tile
            }
            tile.header.maxLinkCount += own;
            crossing += own;
        }
        if (back > 0)
            foreach (DtMeshData tile in tiles)
                tile.header.maxLinkCount += back;
        return crossing;
    }
}
