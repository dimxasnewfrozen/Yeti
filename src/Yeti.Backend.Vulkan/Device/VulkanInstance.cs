using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>The native backend can't run on this machine: no Vulkan loader, a loader below 1.3, or no device that meets the baseline.</summary>
/// <param name="reason">Why, for the log line that announces the fallback to SDL3.</param>
/// <param name="vulkanPresent">Whether Vulkan itself works here (a loader below 1.3, say), so SDL3's device may still run.</param>
internal sealed class VulkanUnsupportedException(string reason, bool vulkanPresent = false) : Exception(reason)
{
    /// <summary>Whether Vulkan itself works here, below the native baseline (the default backend then tries SDL3's device).</summary>
    public bool VulkanPresent { get; } = vulkanPresent;
}

/// <summary>Null-terminated UTF-8 strings in native memory, for the <c>ppEnabled*Names</c> arrays of create infos. Start-up only.</summary>
internal sealed unsafe class Utf8Strings : IDisposable
{
    private readonly byte** _pointers;

    /// <summary>Copies <paramref name="strings"/>.</summary>
    public Utf8Strings(IReadOnlyList<string> strings)
    {
        Count = (uint)strings.Count;
        _pointers = (byte**)NativeMemory.AllocZeroed((nuint)Math.Max(1, strings.Count), (nuint)sizeof(byte*));
        for (var i = 0; i < strings.Count; i++) _pointers[i] = (byte*)Marshal.StringToCoTaskMemUTF8(strings[i]);
    }

    /// <summary>How many.</summary>
    public uint Count { get; }

    /// <summary>The array of pointers.</summary>
    public byte** Pointers => _pointers;

    /// <inheritdoc />
    public void Dispose()
    {
        for (var i = 0; i < Count; i++) Marshal.FreeCoTaskMem((nint)_pointers[i]);
        NativeMemory.Free(_pointers);
    }

    /// <summary>A null-terminated UTF-8 string at <paramref name="text"/> as a .NET string.</summary>
    public static string Read(byte* text) => Marshal.PtrToStringUTF8((nint)text) ?? "";
}

/// <summary>
/// The Vulkan loader, loaded once per process through Vortice (<c>vkInitialize</c>). Never unloaded: devices come and
/// go (tests make several), and the loader stays.
/// </summary>
internal static class VulkanLoader
{
    private static readonly Lock Gate = new();
    private static bool _loaded;

    /// <summary>Loads the loader if needed.</summary>
    /// <exception cref="VulkanUnsupportedException">There is no Vulkan loader (no driver installed).</exception>
    public static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_loaded) return;
            VkResult result;
            try
            {
                result = vkInitialize();
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
            {
                throw new VulkanUnsupportedException("no Vulkan loader (vulkan-1.dll / libvulkan.so.1): " + e.Message);
            }
            if (result != VkResult.Success) throw new VulkanUnsupportedException($"the Vulkan loader did not start ({result})");
            _loaded = true;
        }
    }
}

/// <summary>
/// The native backend's <c>VkInstance</c> (design D4): Vulkan 1.3, the window system's surface extensions, and in Debug
/// builds the Khronos validation layer with a debug messenger routed to the app log, when the layer is installed (the
/// LunarG SDK, or the distribution's package). Synchronization validation is opt-in (<c>YETI_VK_SYNC_VALIDATION=1</c>):
/// CI's lavapipe job turns it on.
/// </summary>
internal sealed unsafe class VulkanInstance : IDisposable
{
    /// <summary>Whether <c>vkCreateInstance</c>'s result means this machine has no usable Vulkan driver (not a bug).</summary>
    internal static bool MeansNoDriver(VkResult result) =>
        result is VkResult.ErrorIncompatibleDriver or VkResult.ErrorInitializationFailed or VkResult.ErrorExtensionNotPresent;

    /// <summary>The validation layer's name.</summary>
    public const string ValidationLayer = "VK_LAYER_KHRONOS_validation";

    /// <summary>The environment variable that turns synchronization validation on (with validation, so in Debug builds).</summary>
    public const string SyncValidationVariable = "YETI_VK_SYNC_VALIDATION";

    private readonly ILogger _log;
    private VkDebugUtilsMessengerEXT _messenger;
    private GCHandle _self;
    private int _errors;
    private int _warnings;

    private VulkanInstance(VkInstance handle, ILogger log)
    {
        Handle = handle;
        Api = new VkInstanceApi(in handle);
        _log = log;
    }

    /// <summary>The instance.</summary>
    public VkInstance Handle { get; }

    /// <summary>Its function table.</summary>
    public VkInstanceApi Api { get; }

    /// <summary>The loader's Vulkan version.</summary>
    public VkVersion LoaderVersion { get; private init; }

    /// <summary>Whether the validation layer is on (Debug builds where it is installed).</summary>
    public bool Validation { get; private init; }

    /// <summary>Whether synchronization validation is on too.</summary>
    public bool SyncValidation { get; private init; }

    /// <summary>Whether <c>VK_EXT_debug_utils</c> is on (object names, labels, the messenger).</summary>
    public bool DebugUtils { get; private init; }

    /// <summary>Validation errors reported so far (any thread).</summary>
    public int ValidationErrors => Volatile.Read(ref _errors);

    /// <summary>Validation warnings reported so far (any thread).</summary>
    public int ValidationWarnings => Volatile.Read(ref _warnings);

    /// <summary>
    /// Creates the instance. <paramref name="surfaceExtensions"/> are the window system's (from SDL), empty for a
    /// device without a window (tests).
    /// </summary>
    /// <exception cref="VulkanUnsupportedException">No loader, or a loader below Vulkan 1.3.</exception>
    /// <exception cref="InvalidOperationException">The driver refused the instance.</exception>
    public static VulkanInstance Create(string appName, IReadOnlyList<string> surfaceExtensions, bool debug, bool syncValidation, ILogger log)
    {
        VulkanLoader.EnsureLoaded();
        var loader = vkEnumerateInstanceVersion();
        if (loader < VkVersion.Version_1_3) throw new VulkanUnsupportedException($"the Vulkan loader is {loader.Major}.{loader.Minor}, below 1.3", vulkanPresent: true);

        var available = InstanceExtensions(null);
        var extensions = new List<string>();
        foreach (var name in surfaceExtensions)
        {
            if (!available.Contains(name)) throw new VulkanUnsupportedException($"the Vulkan loader lacks the window's surface extension {name}");
            if (!extensions.Contains(name)) extensions.Add(name);
        }

        var layers = new List<string>();
        var validation = false;
        var sync = false;
        if (debug)
        {
            if (Layers().Contains(ValidationLayer))
            {
                layers.Add(ValidationLayer);
                validation = true;
                if (syncValidation)
                {
                    if (InstanceExtensions(ValidationLayer).Contains("VK_EXT_validation_features"))
                    {
                        extensions.Add("VK_EXT_validation_features");
                        sync = true;
                    }
                    else
                    {
                        log.LogWarning("Native Vulkan: {Variable} asks for synchronization validation, but the validation layer has no VK_EXT_validation_features.", SyncValidationVariable);
                    }
                }
            }
            else
            {
                log.LogInformation("Native Vulkan: the validation layers ({Layer}) were not found, so validation is off (install the LunarG SDK or the vulkan-validationlayers package).", ValidationLayer);
            }
        }
        var debugUtils = debug && (available.Contains("VK_EXT_debug_utils") || (validation && InstanceExtensions(ValidationLayer).Contains("VK_EXT_debug_utils")));
        if (debugUtils) extensions.Add("VK_EXT_debug_utils");

        using var appNameText = new Utf8Strings([appName, "Yeti"]);
        using var layerNames = new Utf8Strings(layers);
        using var extensionNames = new Utf8Strings(extensions);
        var app = new VkApplicationInfo
        {
            pApplicationName = appNameText.Pointers[0],
            applicationVersion = new VkVersion(1, 0, 0),
            pEngineName = appNameText.Pointers[1],
            engineVersion = new VkVersion(0, 1, 0),
            apiVersion = VkVersion.Version_1_3,
        };
        var create = new VkInstanceCreateInfo
        {
            pApplicationInfo = &app,
            enabledLayerCount = layerNames.Count,
            ppEnabledLayerNames = layerNames.Pointers,
            enabledExtensionCount = extensionNames.Count,
            ppEnabledExtensionNames = extensionNames.Pointers,
        };
        var syncFeature = VkValidationFeatureEnableEXT.SynchronizationValidation;
        var features = new VkValidationFeaturesEXT { enabledValidationFeatureCount = 1, pEnabledValidationFeatures = &syncFeature };
        if (sync) create.pNext = &features;
        VkInstance handle;
        var result = vkCreateInstance(&create, &handle);
        // No usable driver (no ICD installed, or none for this API version): unsupported, so the app falls back to SDL3.
        if (MeansNoDriver(result))
            throw new VulkanUnsupportedException($"vkCreateInstance failed: {result} (no usable Vulkan driver)");
        if (result != VkResult.Success) throw new InvalidOperationException($"vkCreateInstance failed: {result}");

        var instance = new VulkanInstance(handle, log)
        {
            LoaderVersion = loader,
            Validation = validation,
            SyncValidation = sync,
            DebugUtils = debugUtils,
        };
        if (debugUtils) instance.CreateMessenger();
        return instance;
    }

    private void CreateMessenger()
    {
        _self = GCHandle.Alloc(this);
        var info = new VkDebugUtilsMessengerCreateInfoEXT
        {
            messageSeverity = VkDebugUtilsMessageSeverityFlagsEXT.Warning | VkDebugUtilsMessageSeverityFlagsEXT.Error,
            messageType = VkDebugUtilsMessageTypeFlagsEXT.General | VkDebugUtilsMessageTypeFlagsEXT.Validation | VkDebugUtilsMessageTypeFlagsEXT.Performance,
            pfnUserCallback = &OnMessage,
            pUserData = (void*)GCHandle.ToIntPtr(_self),
        };
        VkDebugUtilsMessengerEXT messenger;
        if (Api.vkCreateDebugUtilsMessengerEXT(&info, &messenger) == VkResult.Success) _messenger = messenger;
        else _log.LogWarning("Native Vulkan: the debug messenger could not be created; validation messages go only to the layer's own output.");
    }

    /// <summary>The debug messenger: validation errors and warnings to the app log, counted for the self-test.</summary>
    [UnmanagedCallersOnly]
    private static uint OnMessage(VkDebugUtilsMessageSeverityFlagsEXT severity, VkDebugUtilsMessageTypeFlagsEXT types,
        VkDebugUtilsMessengerCallbackDataEXT* data, void* user)
    {
        try
        {
            if (GCHandle.FromIntPtr((nint)user).Target is not VulkanInstance instance) return 0;
            var message = data == null || data->pMessage == null ? "" : Utf8Strings.Read(data->pMessage);
            if ((severity & VkDebugUtilsMessageSeverityFlagsEXT.Error) != 0)
            {
                // Validation errors are counted whatever their type: synchronization hazards come as errors too.
                Interlocked.Increment(ref instance._errors);
                instance._log.LogError("Vulkan {Types}: {Message}", types, message);
            }
            else
            {
                if ((types & VkDebugUtilsMessageTypeFlagsEXT.Validation) != 0) Interlocked.Increment(ref instance._warnings);
                instance._log.LogWarning("Vulkan {Types}: {Message}", types, message);
            }
        }
        catch (Exception)
        {
            // Never throw into the driver.
        }
        return 0; // VK_FALSE: don't abort the call
    }

    /// <summary>The instance layers installed.</summary>
    private static HashSet<string> Layers()
    {
        uint count = 0;
        vkEnumerateInstanceLayerProperties(&count, null);
        var layers = new VkLayerProperties[count];
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (count == 0) return names;
        fixed (VkLayerProperties* p = layers)
        {
            vkEnumerateInstanceLayerProperties(&count, p);
            for (var i = 0; i < count; i++) names.Add(Utf8Strings.Read(p[i].layerName));
        }
        return names;
    }

    /// <summary>The instance extensions, of the loader and implicit layers (<paramref name="layer"/> null) or of one layer.</summary>
    private static HashSet<string> InstanceExtensions(string? layer)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var layerName = layer == null ? 0 : Marshal.StringToCoTaskMemUTF8(layer);
        try
        {
            uint count = 0;
            vkEnumerateInstanceExtensionProperties((byte*)layerName, &count, null);
            if (count == 0) return names;
            var extensions = new VkExtensionProperties[count];
            fixed (VkExtensionProperties* p = extensions)
            {
                vkEnumerateInstanceExtensionProperties((byte*)layerName, &count, p);
                for (var i = 0; i < count; i++) names.Add(Utf8Strings.Read(p[i].extensionName));
            }
        }
        finally
        {
            if (layerName != 0) Marshal.FreeCoTaskMem(layerName);
        }
        return names;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_messenger.IsNotNull) Api.vkDestroyDebugUtilsMessengerEXT(_messenger);
        _messenger = default;
        Api.vkDestroyInstance();
        if (_self.IsAllocated) _self.Free();
    }
}
