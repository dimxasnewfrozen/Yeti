using System.Runtime.InteropServices;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// Shader reflection reads SPIRV-Cross's names without touching memory past their terminator. Vortice's own
/// <c>GetName</c> did, which crashed the test process now and then (CI on 2026-12-22): here every name ends right
/// before a page that can't be read.
/// </summary>
public unsafe class NativeStringTests
{
    private const int Page = 4096;

    [DllImport("kernel32")] private static extern byte* VirtualAlloc(void* address, nuint size, uint type, uint protect);
    [DllImport("kernel32")] private static extern int VirtualProtect(void* address, nuint size, uint protect, out uint old);
    [DllImport("kernel32")] private static extern int VirtualFree(void* address, nuint size, uint type);

    [Fact]
    public void Names_that_end_at_an_unreadable_page_are_read_whole()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only: it needs a guard page");
        var memory = VirtualAlloc(null, 2 * Page, 0x3000, 0x04); // commit + reserve, read-write
        Assert.True(memory != null);
        try
        {
            Assert.NotEqual(0, VirtualProtect(memory + Page, Page, 0x01, out _)); // no access
            for (var length = 0; length < 80; length++)
            {
                var text = memory + Page - length - 1;
                new Span<byte>(text, length).Fill((byte)'x');
                text[length] = 0;
                Assert.Equal(new string('x', length), SpirvReflector.Text(text));
            }
        }
        finally
        {
            _ = VirtualFree(memory, 0, 0x8000);
        }
        Assert.Equal("", SpirvReflector.Text(null));
    }
}
