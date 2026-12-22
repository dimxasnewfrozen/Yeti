using System.Runtime.InteropServices;
using System.Text;

namespace Yeti.Steam;

/// <summary>
/// Yeti's own binding of Valve's flat C API (<c>steam_api_flat.h</c>, Steamworks SDK 1.65 tested). The library is
/// loaded lazily with <see cref="NativeLibrary.TryLoad(string, out nint)"/> from the app folder (or
/// <see cref="SteamConfig.LibraryPath"/>), and each of the 43 functions is resolved by name into an unmanaged function
/// pointer, so an app without the plugin never touches <c>steam_api</c>, and a missing function is a clear error
/// instead of a crash. Valve's library is never part of Yeti: the game developer supplies it from their own SDK.
/// </summary>
/// <remarks>
/// Interface accessors carry a version suffix (<c>SteamAPI_SteamUserStats_v013</c>) that changes between SDKs; each is
/// looked up newest first from a short list, and the method exports themselves are stable. C++ <c>bool</c> is one byte.
/// </remarks>
internal sealed unsafe class SteamNativeApi(string? libraryPath = null) : ISteamApi
{
    /// <summary>Valve's library file name on this OS.</summary>
    public static string LibraryName =>
        OperatingSystem.IsWindows() ? "steam_api64.dll" : OperatingSystem.IsMacOS() ? "libsteam_api.dylib" : "libsteam_api.so";

    private nint _lib;
    private int _pipe;
    private nint _user, _friends, _utils, _stats, _storage, _apps;
    private byte[] _callbackBuffer = new byte[1024];

    // Core and manual dispatch.
    private delegate* unmanaged[Cdecl]<uint, byte> _restartAppIfNecessary;
    private delegate* unmanaged[Cdecl]<byte*, int> _initFlat;
    private delegate* unmanaged[Cdecl]<void> _shutdown;
    private delegate* unmanaged[Cdecl]<void> _manualDispatchInit;
    private delegate* unmanaged[Cdecl]<int> _getPipe;
    private delegate* unmanaged[Cdecl]<int, void> _runFrame;
    private delegate* unmanaged[Cdecl]<int, CallbackMsg*, byte> _getNextCallback;
    private delegate* unmanaged[Cdecl]<int, void> _freeLastCallback;
    // Accessors.
    private delegate* unmanaged[Cdecl]<nint> _accessUser, _accessFriends, _accessUtils, _accessStats, _accessStorage, _accessApps;
    // ISteamUserStats.
    private delegate* unmanaged[Cdecl]<nint, byte*, byte*, byte> _getAchievement;
    private delegate* unmanaged[Cdecl]<nint, byte*, byte> _setAchievement, _clearAchievement;
    private delegate* unmanaged[Cdecl]<nint, byte*, uint, uint, byte> _indicateProgress;
    private delegate* unmanaged[Cdecl]<nint, byte*, int*, byte> _getStatInt;
    private delegate* unmanaged[Cdecl]<nint, byte*, int, byte> _setStatInt;
    private delegate* unmanaged[Cdecl]<nint, byte*, float*, byte> _getStatFloat;
    private delegate* unmanaged[Cdecl]<nint, byte*, float, byte> _setStatFloat;
    private delegate* unmanaged[Cdecl]<nint, byte> _storeStats;
    // ISteamFriends.
    private delegate* unmanaged[Cdecl]<nint, byte*, byte*, byte> _setRichPresence;
    private delegate* unmanaged[Cdecl]<nint, void> _clearRichPresence;
    private delegate* unmanaged[Cdecl]<nint, byte*, void> _activateOverlay;
    private delegate* unmanaged[Cdecl]<nint, byte*, int, void> _activateOverlayToWebPage;
    private delegate* unmanaged[Cdecl]<nint, uint, int, void> _activateOverlayToStore;
    private delegate* unmanaged[Cdecl]<nint, byte*> _getPersonaName;
    // ISteamUtils, ISteamUser, ISteamApps.
    private delegate* unmanaged[Cdecl]<nint, byte> _isOverlayEnabled;
    private delegate* unmanaged[Cdecl]<nint, uint> _getAppId;
    private delegate* unmanaged[Cdecl]<nint, ulong> _getSteamId;
    private delegate* unmanaged[Cdecl]<nint, byte*> _getLanguage;
    // ISteamRemoteStorage.
    private delegate* unmanaged[Cdecl]<nint, byte*, byte*, int, byte> _fileWrite;
    private delegate* unmanaged[Cdecl]<nint, byte*, byte*, int, int> _fileRead;
    private delegate* unmanaged[Cdecl]<nint, byte*, byte> _fileExists, _fileDelete;
    private delegate* unmanaged[Cdecl]<nint, byte*, int> _getFileSize;
    private delegate* unmanaged[Cdecl]<nint, byte*, long> _getFileTimestamp;
    private delegate* unmanaged[Cdecl]<nint, int> _getFileCount;
    private delegate* unmanaged[Cdecl]<nint, int, int*, byte*> _getFileNameAndSize;
    private delegate* unmanaged[Cdecl]<nint, byte> _cloudForAccount, _cloudForApp;

    /// <summary>Steamworks' <c>CallbackMsg_t</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct CallbackMsg
    {
        public int User;
        public int Callback;
        public byte* Param;
        public int ParamSize;
    }

    public bool TryLoad(out string? error)
    {
        error = null;
        var path = libraryPath ?? LibraryName;
        if (!NativeLibrary.TryLoad(path, typeof(SteamNativeApi).Assembly, DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.ApplicationDirectory, out _lib)
            && !NativeLibrary.TryLoad(path, out _lib))
        {
            error = $"{path} not found (copy it from your Steamworks SDK's redistributable_bin; Yeti doesn't ship it)";
            return false;
        }
        try
        {
            Resolve();
            return true;
        }
        catch (EntryPointNotFoundException e)
        {
            error = $"{path} is missing {e.Message}; Yeti.Steam is tested with Steamworks SDK 1.65";
            NativeLibrary.Free(_lib);
            _lib = 0;
            return false;
        }
    }

    private nint Export(string name) =>
        NativeLibrary.TryGetExport(_lib, name, out var address) ? address : throw new EntryPointNotFoundException(name);

    private nint Accessor(params string[] names)
    {
        foreach (var name in names)
            if (NativeLibrary.TryGetExport(_lib, name, out var address)) return address;
        throw new EntryPointNotFoundException(names[0]);
    }

    private void Resolve()
    {
        _restartAppIfNecessary = (delegate* unmanaged[Cdecl]<uint, byte>)Export("SteamAPI_RestartAppIfNecessary");
        _initFlat = (delegate* unmanaged[Cdecl]<byte*, int>)Export("SteamAPI_InitFlat");
        _shutdown = (delegate* unmanaged[Cdecl]<void>)Export("SteamAPI_Shutdown");
        _manualDispatchInit = (delegate* unmanaged[Cdecl]<void>)Export("SteamAPI_ManualDispatch_Init");
        _getPipe = (delegate* unmanaged[Cdecl]<int>)Export("SteamAPI_GetHSteamPipe");
        _runFrame = (delegate* unmanaged[Cdecl]<int, void>)Export("SteamAPI_ManualDispatch_RunFrame");
        _getNextCallback = (delegate* unmanaged[Cdecl]<int, CallbackMsg*, byte>)Export("SteamAPI_ManualDispatch_GetNextCallback");
        _freeLastCallback = (delegate* unmanaged[Cdecl]<int, void>)Export("SteamAPI_ManualDispatch_FreeLastCallback");

        _accessUser = (delegate* unmanaged[Cdecl]<nint>)Accessor("SteamAPI_SteamUser_v023", "SteamAPI_SteamUser_v022", "SteamAPI_SteamUser_v021");
        _accessFriends = (delegate* unmanaged[Cdecl]<nint>)Accessor("SteamAPI_SteamFriends_v018", "SteamAPI_SteamFriends_v017");
        _accessUtils = (delegate* unmanaged[Cdecl]<nint>)Accessor("SteamAPI_SteamUtils_v010", "SteamAPI_SteamUtils_v009");
        _accessStats = (delegate* unmanaged[Cdecl]<nint>)Accessor("SteamAPI_SteamUserStats_v013", "SteamAPI_SteamUserStats_v012");
        _accessStorage = (delegate* unmanaged[Cdecl]<nint>)Accessor("SteamAPI_SteamRemoteStorage_v016");
        _accessApps = (delegate* unmanaged[Cdecl]<nint>)Accessor("SteamAPI_SteamApps_v008");

        _getAchievement = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, byte>)Export("SteamAPI_ISteamUserStats_GetAchievement");
        _setAchievement = (delegate* unmanaged[Cdecl]<nint, byte*, byte>)Export("SteamAPI_ISteamUserStats_SetAchievement");
        _clearAchievement = (delegate* unmanaged[Cdecl]<nint, byte*, byte>)Export("SteamAPI_ISteamUserStats_ClearAchievement");
        _indicateProgress = (delegate* unmanaged[Cdecl]<nint, byte*, uint, uint, byte>)Export("SteamAPI_ISteamUserStats_IndicateAchievementProgress");
        _getStatInt = (delegate* unmanaged[Cdecl]<nint, byte*, int*, byte>)Export("SteamAPI_ISteamUserStats_GetStatInt32");
        _setStatInt = (delegate* unmanaged[Cdecl]<nint, byte*, int, byte>)Export("SteamAPI_ISteamUserStats_SetStatInt32");
        _getStatFloat = (delegate* unmanaged[Cdecl]<nint, byte*, float*, byte>)Export("SteamAPI_ISteamUserStats_GetStatFloat");
        _setStatFloat = (delegate* unmanaged[Cdecl]<nint, byte*, float, byte>)Export("SteamAPI_ISteamUserStats_SetStatFloat");
        _storeStats = (delegate* unmanaged[Cdecl]<nint, byte>)Export("SteamAPI_ISteamUserStats_StoreStats");

        _setRichPresence = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, byte>)Export("SteamAPI_ISteamFriends_SetRichPresence");
        _clearRichPresence = (delegate* unmanaged[Cdecl]<nint, void>)Export("SteamAPI_ISteamFriends_ClearRichPresence");
        _activateOverlay = (delegate* unmanaged[Cdecl]<nint, byte*, void>)Export("SteamAPI_ISteamFriends_ActivateGameOverlay");
        _activateOverlayToWebPage = (delegate* unmanaged[Cdecl]<nint, byte*, int, void>)Export("SteamAPI_ISteamFriends_ActivateGameOverlayToWebPage");
        _activateOverlayToStore = (delegate* unmanaged[Cdecl]<nint, uint, int, void>)Export("SteamAPI_ISteamFriends_ActivateGameOverlayToStore");
        _getPersonaName = (delegate* unmanaged[Cdecl]<nint, byte*>)Export("SteamAPI_ISteamFriends_GetPersonaName");

        _isOverlayEnabled = (delegate* unmanaged[Cdecl]<nint, byte>)Export("SteamAPI_ISteamUtils_IsOverlayEnabled");
        _getAppId = (delegate* unmanaged[Cdecl]<nint, uint>)Export("SteamAPI_ISteamUtils_GetAppID");
        _getSteamId = (delegate* unmanaged[Cdecl]<nint, ulong>)Export("SteamAPI_ISteamUser_GetSteamID");
        _getLanguage = (delegate* unmanaged[Cdecl]<nint, byte*>)Export("SteamAPI_ISteamApps_GetCurrentGameLanguage");

        _fileWrite = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, int, byte>)Export("SteamAPI_ISteamRemoteStorage_FileWrite");
        _fileRead = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, int, int>)Export("SteamAPI_ISteamRemoteStorage_FileRead");
        _fileExists = (delegate* unmanaged[Cdecl]<nint, byte*, byte>)Export("SteamAPI_ISteamRemoteStorage_FileExists");
        _fileDelete = (delegate* unmanaged[Cdecl]<nint, byte*, byte>)Export("SteamAPI_ISteamRemoteStorage_FileDelete");
        _getFileSize = (delegate* unmanaged[Cdecl]<nint, byte*, int>)Export("SteamAPI_ISteamRemoteStorage_GetFileSize");
        _getFileTimestamp = (delegate* unmanaged[Cdecl]<nint, byte*, long>)Export("SteamAPI_ISteamRemoteStorage_GetFileTimestamp");
        _getFileCount = (delegate* unmanaged[Cdecl]<nint, int>)Export("SteamAPI_ISteamRemoteStorage_GetFileCount");
        _getFileNameAndSize = (delegate* unmanaged[Cdecl]<nint, int, int*, byte*>)Export("SteamAPI_ISteamRemoteStorage_GetFileNameAndSize");
        _cloudForAccount = (delegate* unmanaged[Cdecl]<nint, byte>)Export("SteamAPI_ISteamRemoteStorage_IsCloudEnabledForAccount");
        _cloudForApp = (delegate* unmanaged[Cdecl]<nint, byte>)Export("SteamAPI_ISteamRemoteStorage_IsCloudEnabledForApp");
    }

    public bool RestartAppIfNecessary(uint appId) => _restartAppIfNecessary(appId) != 0;

    public SteamInitResult Init(out string? error)
    {
        var message = stackalloc byte[1024]; // SteamErrMsg
        message[0] = 0;
        var result = (SteamInitResult)_initFlat(message);
        error = result == SteamInitResult.Ok ? null : Utf8(message);
        if (result != SteamInitResult.Ok) return result;
        _manualDispatchInit();
        _pipe = _getPipe();
        _user = _accessUser();
        _friends = _accessFriends();
        _utils = _accessUtils();
        _stats = _accessStats();
        _storage = _accessStorage();
        _apps = _accessApps();
        return result;
    }

    public void Shutdown() => _shutdown();

    public void RunFrame() => _runFrame(_pipe);

    public bool TryGetNextEvent(out SteamEvent e)
    {
        CallbackMsg msg;
        while (_getNextCallback(_pipe, &msg) != 0)
        {
            var handled = false;
            e = default;
            try
            {
                if (msg.Param != null && msg.ParamSize >= 0)
                {
                    if (msg.ParamSize > _callbackBuffer.Length) _callbackBuffer = new byte[msg.ParamSize];
                    new ReadOnlySpan<byte>(msg.Param, msg.ParamSize).CopyTo(_callbackBuffer);
                    handled = SteamCallbacks.TryParse(msg.Callback, _callbackBuffer.AsSpan(0, msg.ParamSize), SteamCallbacks.LargePack, out e);
                }
            }
            finally
            {
                _freeLastCallback(_pipe);
            }
            if (handled) return true;
        }
        e = default;
        return false;
    }

    public uint GetAppId() => _getAppId(_utils);

    public ulong GetSteamId() => _getSteamId(_user);

    public string GetPersonaName() => Utf8(_getPersonaName(_friends));

    public string GetLanguage() => Utf8(_getLanguage(_apps));

    public bool GetAchievement(string name, out bool achieved)
    {
        byte value = 0;
        bool ok;
        fixed (byte* n = Z(name)) ok = _getAchievement(_stats, n, &value) != 0;
        achieved = value != 0;
        return ok;
    }

    public bool SetAchievement(string name)
    {
        fixed (byte* n = Z(name)) return _setAchievement(_stats, n) != 0;
    }

    public bool ClearAchievement(string name)
    {
        fixed (byte* n = Z(name)) return _clearAchievement(_stats, n) != 0;
    }

    public bool IndicateAchievementProgress(string name, uint current, uint max)
    {
        fixed (byte* n = Z(name)) return _indicateProgress(_stats, n, current, max) != 0;
    }

    public bool GetStat(string name, out int value)
    {
        var v = 0;
        bool ok;
        fixed (byte* n = Z(name)) ok = _getStatInt(_stats, n, &v) != 0;
        value = v;
        return ok;
    }

    public bool SetStat(string name, int value)
    {
        fixed (byte* n = Z(name)) return _setStatInt(_stats, n, value) != 0;
    }

    public bool GetStat(string name, out float value)
    {
        float v = 0;
        bool ok;
        fixed (byte* n = Z(name)) ok = _getStatFloat(_stats, n, &v) != 0;
        value = v;
        return ok;
    }

    public bool SetStat(string name, float value)
    {
        fixed (byte* n = Z(name)) return _setStatFloat(_stats, n, value) != 0;
    }

    public bool StoreStats() => _storeStats(_stats) != 0;

    public bool SetRichPresence(string key, string? value)
    {
        fixed (byte* k = Z(key))
        fixed (byte* v = Z(value ?? ""))
            return _setRichPresence(_friends, k, v) != 0;
    }

    public void ClearRichPresence() => _clearRichPresence(_friends);

    public bool IsOverlayEnabled() => _isOverlayEnabled(_utils) != 0;

    public void ActivateOverlay(string dialog)
    {
        fixed (byte* d = Z(dialog)) _activateOverlay(_friends, d);
    }

    public void ActivateOverlayToStore(uint appId) => _activateOverlayToStore(_friends, appId, 0); // k_EOverlayToStoreFlag_None

    public void ActivateOverlayToWebPage(string url)
    {
        fixed (byte* u = Z(url)) _activateOverlayToWebPage(_friends, u, 0); // k_EActivateGameOverlayToWebPageMode_Default
    }

    public bool IsCloudEnabled() => _cloudForAccount(_storage) != 0 && _cloudForApp(_storage) != 0;

    public bool FileWrite(string name, ReadOnlySpan<byte> data)
    {
        fixed (byte* n = Z(name))
        fixed (byte* d = data)
            return _fileWrite(_storage, n, d, data.Length) != 0;
    }

    public byte[]? FileRead(string name)
    {
        fixed (byte* n = Z(name))
        {
            if (_fileExists(_storage, n) == 0) return null;
            var size = _getFileSize(_storage, n);
            if (size < 0) return null;
            var data = new byte[size];
            fixed (byte* d = data)
            {
                var read = size == 0 ? 0 : _fileRead(_storage, n, d, size);
                return read == size ? data : null;
            }
        }
    }

    public bool FileExists(string name)
    {
        fixed (byte* n = Z(name)) return _fileExists(_storage, n) != 0;
    }

    public bool FileDelete(string name)
    {
        fixed (byte* n = Z(name)) return _fileDelete(_storage, n) != 0;
    }

    public long GetFileTimestamp(string name)
    {
        fixed (byte* n = Z(name)) return _getFileTimestamp(_storage, n);
    }

    public int GetFileCount() => _getFileCount(_storage);

    public string? GetFileName(int index)
    {
        int size;
        var name = _getFileNameAndSize(_storage, index, &size);
        return name == null ? null : Utf8(name);
    }

    /// <summary>A NUL-terminated UTF-8 copy for a <c>const char*</c> argument.</summary>
    private static byte[] Z(string text)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(text) + 1];
        Encoding.UTF8.GetBytes(text, bytes);
        return bytes;
    }

    private static string Utf8(byte* text) => text == null ? "" : Marshal.PtrToStringUTF8((nint)text) ?? "";
}
