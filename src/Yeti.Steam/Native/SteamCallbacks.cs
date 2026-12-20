using System.Buffers.Binary;
using System.Text;

namespace Yeti.Steam;

/// <summary>
/// Parses the callback structs Yeti handles from their raw bytes. Valve packs callback structs to 8 bytes on Windows and
/// to 4 on Linux and macOS (<c>VALVE_CALLBACK_PACK_LARGE</c>/<c>SMALL</c>), which moves fields that follow a 4-byte one:
/// the offsets below are written out for both.
/// </summary>
internal static class SteamCallbacks
{
    /// <summary>Callback ids: the interface's base (<c>k_i*Callbacks</c>) plus the struct's number.</summary>
    public const int GameOverlayActivated = 300 + 31, GameRichPresenceJoinRequested = 300 + 37,
        SteamShutdown = 700 + 4, UserStatsReceived = 1100 + 1, UserStatsStored = 1100 + 2;

    /// <summary>Whether callbacks use the large (8-byte) pack: Windows.</summary>
    public static bool LargePack => OperatingSystem.IsWindows();

    /// <summary>Parses a callback; false for ids Yeti doesn't handle, or a struct shorter than its layout.</summary>
    public static bool TryParse(int id, ReadOnlySpan<byte> data, bool largePack, out SteamEvent e)
    {
        e = default;
        switch (id)
        {
            case GameOverlayActivated:
                // uint8 m_bActive; bool m_bUserInitiated; AppId_t m_nAppID (4-aligned); uint32 m_dwOverlayPID
                if (data.Length < 1) return false;
                e = new SteamEvent(SteamEventKind.OverlayActivated, Active: data[0] != 0);
                return true;
            case UserStatsReceived:
            {
                // uint64 m_nGameID; EResult m_eResult; CSteamID m_steamIDUser (offset 12 packed to 4, 16 packed to 8)
                var userOffset = largePack ? 16 : 12;
                if (data.Length < userOffset + 8) return false;
                e = new SteamEvent(SteamEventKind.UserStatsReceived, Result: BinaryPrimitives.ReadInt32LittleEndian(data[8..]),
                    SteamId: BinaryPrimitives.ReadUInt64LittleEndian(data[userOffset..]));
                return true;
            }
            case UserStatsStored:
                // uint64 m_nGameID; EResult m_eResult
                if (data.Length < 12) return false;
                e = new SteamEvent(SteamEventKind.UserStatsStored, Result: BinaryPrimitives.ReadInt32LittleEndian(data[8..]));
                return true;
            case GameRichPresenceJoinRequested:
            {
                // CSteamID m_steamIDFriend; char m_rgchConnect[256]
                if (data.Length < 8) return false;
                var connect = data[8..Math.Min(data.Length, 8 + 256)];
                var end = connect.IndexOf((byte)0);
                e = new SteamEvent(SteamEventKind.JoinRequested, SteamId: BinaryPrimitives.ReadUInt64LittleEndian(data),
                    Text: Encoding.UTF8.GetString(end >= 0 ? connect[..end] : connect));
                return true;
            }
            case SteamShutdown:
                e = new SteamEvent(SteamEventKind.Shutdown);
                return true;
            default:
                return false;
        }
    }
}
