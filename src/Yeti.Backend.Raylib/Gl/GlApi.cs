using System.Runtime.InteropServices;
using Raylib_cs;

namespace Yeti.Backend.Raylib;

/// <summary>
/// The raw OpenGL 3.3 entry points the device uses, resolved from the current context
/// through rlgl's loader (falling back to GLFW's, which also finds the GL 1.x functions <c>wglGetProcAddress</c>
/// doesn't). Loaded once, on first use, which is always after the window exists. Also holds the timer-query
/// entry points the render profiler uses (moved here from <c>RenderProfiling</c> in S3).
/// </summary>
internal static unsafe class GlApi
{
    // ------------------------------------------------------------------ constants
#pragma warning disable CS1591 // GL enum values: named as in the GL headers, documented there.
    public const int DepthBufferBit = 0x0100, ColorBufferBit = 0x4000;
    public const int Points = 0x0000, Lines = 0x0001, Triangles = 0x0004;
    public const int Never = 0x0200, Less = 0x0201, Equal = 0x0202, LEqual = 0x0203, Greater = 0x0204, NotEqual = 0x0205, GEqual = 0x0206, Always = 0x0207;
    public const int Zero = 0, One = 1, SrcColor = 0x0300, OneMinusSrcColor = 0x0301, SrcAlpha = 0x0302, OneMinusSrcAlpha = 0x0303;
    public const int DstAlpha = 0x0304, OneMinusDstAlpha = 0x0305, DstColor = 0x0306, OneMinusDstColor = 0x0307;
    public const int FuncAdd = 0x8006, Min = 0x8007, Max = 0x8008, FuncSubtract = 0x800A, FuncReverseSubtract = 0x800B;
    public const int Front = 0x0404, Back = 0x0405, Cw = 0x0900, Ccw = 0x0901;
    public const int CullFaceCap = 0x0B44, DepthTest = 0x0B71, Blend = 0x0BE2, ScissorTest = 0x0C11;
    public const int CullFaceMode = 0x0B45, FrontFaceMode = 0x0B46, DepthWriteMask = 0x0B72, DepthFunc = 0x0B74;
    public const int Viewport = 0x0BA2, ScissorBox = 0x0C10, ColorWriteMask = 0x0C23;
    public const int BlendSrcRgb = 0x80C9, BlendDstRgb = 0x80C8, BlendSrcAlpha = 0x80CB, BlendDstAlpha = 0x80CA;
    public const int BlendEquationRgb = 0x8009, BlendEquationAlpha = 0x883D;
    public const int CurrentProgram = 0x8B8D, VertexArrayBinding = 0x85B5, ActiveTextureBinding = 0x84E0, TextureBinding2D = 0x8069;
    public const int ArrayBufferBinding = 0x8894, FramebufferBinding = 0x8CA6, MaxTextureSize = 0x0D33, MaxSamples = 0x8D57;
    public const int UnsignedByte = 0x1401, UnsignedShort = 0x1403, UnsignedInt = 0x1405, Float = 0x1406, HalfFloat = 0x140B;
    public const int ArrayBuffer = 0x8892, ElementArrayBuffer = 0x8893, UniformBuffer = 0x8A11, StaticDraw = 0x88E4, DynamicDraw = 0x88E8, StreamDraw = 0x88E0;
    public const int Texture2D = 0x0DE1, Texture2DMultisample = 0x9100, Texture0 = 0x84C0;
    public const int TextureMinFilter = 0x2801, TextureMagFilter = 0x2800, TextureWrapS = 0x2802, TextureWrapT = 0x2803;
    public const int TextureBaseLevel = 0x813C, TextureMaxLevel = 0x813D, TextureCompareMode = 0x884C, TextureCompareFunc = 0x884D, CompareRefToTexture = 0x884E;
    public const int Nearest = 0x2600, Linear = 0x2601, NearestMipmapNearest = 0x2700, LinearMipmapNearest = 0x2701, NearestMipmapLinear = 0x2702, LinearMipmapLinear = 0x2703;
    public const int Repeat = 0x2901, ClampToEdge = 0x812F, MirroredRepeat = 0x8370;
    public const int Red = 0x1903, Rgba = 0x1908, DepthComponent = 0x1902, Rg = 0x8227, Rg16F = 0x822F;
    public const int Rgba8 = 0x8058, Rgba16F = 0x881A, Rgba32F = 0x8814, R32F = 0x822E, R8 = 0x8229, DepthComponent24 = 0x81A6, DepthComponent32F = 0x8CAC;
    public const int Framebuffer = 0x8D40, ReadFramebuffer = 0x8CA8, DrawFramebuffer = 0x8CA9, ColorAttachment0 = 0x8CE0, DepthAttachment = 0x8D00;
    public const int FramebufferComplete = 0x8CD5, ColorAttachmentNone = 0, BackBuffer = 0x0405;
    public const int PackAlignment = 0x0D05, UnpackAlignment = 0x0CF5;
    public const int VertexShader = 0x8B31, FragmentShader = 0x8B30, CompileStatus = 0x8B81, LinkStatus = 0x8B82, InfoLogLength = 0x8B84;
    public const int ActiveUniforms = 0x8B86, ActiveAttributes = 0x8B89;
    public const int FloatVec2 = 0x8B50, FloatVec3 = 0x8B51, FloatVec4 = 0x8B52, IntType = 0x1404, IntVec2 = 0x8B53, IntVec3 = 0x8B54, IntVec4 = 0x8B55;
    public const int Bool = 0x8B56, BoolVec2 = 0x8B57, BoolVec3 = 0x8B58, BoolVec4 = 0x8B59, FloatMat3 = 0x8B5B, FloatMat4 = 0x8B5C;
    public const int Timestamp = 0x8E28, QueryResult = 0x8866, QueryResultAvailable = 0x8867;
    public const int DebugSourceApplication = 0x824A, ColorBuffer = 0x1800, DepthBuffer = 0x1801;
    public const int ReadFramebufferBinding = 0x8CAA;
    public const int Extensions = 0x1F03, NumExtensions = 0x821D;
    public const int Vendor = 0x1F00, Renderer = 0x1F01, Version = 0x1F02;
    public const int CompressedRgbaS3tcDxt1 = 0x83F1, CompressedRedRgtc1 = 0x8DBB, CompressedRgRgtc2 = 0x8DBD, CompressedRgbaBptcUnorm = 0x8E8C;
#pragma warning restore CS1591

    // ------------------------------------------------------------------ entry points
#pragma warning disable CS1591, CA2211 // a C function table, filled once by Load()
    public static delegate* unmanaged<int, void> Enable, Disable;
    public static delegate* unmanaged<int, byte> IsEnabled;
    public static delegate* unmanaged<int, int*, void> GetIntegerv;
    public static delegate* unmanaged<int, byte*, void> GetBooleanv;
    public static delegate* unmanaged<int> GetError;
    public static delegate* unmanaged<int, int, int, int, void> BlendFuncSeparate;
    public static delegate* unmanaged<int, int, void> BlendEquationSeparate;
    public static delegate* unmanaged<int, void> DepthFuncFn;
    public static delegate* unmanaged<byte, void> DepthMask;
    public static delegate* unmanaged<int, void> CullFace, FrontFace;
    public static delegate* unmanaged<byte, byte, byte, byte, void> ColorMask;
    public static delegate* unmanaged<int, int, int, int, void> Scissor, ViewportFn;
    public static delegate* unmanaged<double, double, void> DepthRange;
    public static delegate* unmanaged<float, float, float, float, void> ClearColor;
    public static delegate* unmanaged<double, void> ClearDepth;
    public static delegate* unmanaged<int, void> Clear;
    public static delegate* unmanaged<int, int, float*, void> ClearBufferfv;
    public static delegate* unmanaged<uint, void> UseProgram, BindVertexArray;
    public static delegate* unmanaged<int, uint*, void> GenVertexArrays, DeleteVertexArrays, GenBuffers, DeleteBuffers, GenTextures, DeleteTextures, GenFramebuffers, DeleteFramebuffers;
    public static delegate* unmanaged<int, uint, void> BindBuffer, BindTexture, BindFramebuffer;
    public static delegate* unmanaged<int, nint, void*, int, void> BufferData;
    public static delegate* unmanaged<int, nint, nint, void*, void> BufferSubData;
    public static delegate* unmanaged<uint, int, int, byte, int, nint, void> VertexAttribPointer;
    public static delegate* unmanaged<uint, void> EnableVertexAttribArray, DisableVertexAttribArray;
    public static delegate* unmanaged<uint, uint, void> VertexAttribDivisor;
    public static delegate* unmanaged<uint, float, float, float, float, void> VertexAttrib4f;
    public static delegate* unmanaged<int, int, int, int, void> DrawArraysInstanced;
    public static delegate* unmanaged<int, int, int, nint, int, int, void> DrawElementsInstancedBaseVertex;
    public static delegate* unmanaged<int, void> ActiveTexture;
    public static delegate* unmanaged<int, int, int, int, int, int, int, int, void*, void> TexImage2D;
    public static delegate* unmanaged<int, int, int, int, int, byte, void> TexImage2DMultisample;
    public static delegate* unmanaged<int, int, int, int, int, int, int, int, void*, void> TexSubImage2D;
    public static delegate* unmanaged<int, int, int, int, int, int, int, void*, void> CompressedTexImage2D;
    public static delegate* unmanaged<int, int, int, int, int, int, int, int, void*, void> CompressedTexSubImage2D;
    public static delegate* unmanaged<int, uint, byte*> GetStringi;
    public static delegate* unmanaged<int, byte*> GetString;
    public static delegate* unmanaged<int, int, int, void> TexParameteri;
    public static delegate* unmanaged<int, int, void> PixelStorei;
    public static delegate* unmanaged<int, void> GenerateMipmap;
    public static delegate* unmanaged<int, int, int, uint, int, void> FramebufferTexture2D;
    public static delegate* unmanaged<int, int> CheckFramebufferStatus;
    public static delegate* unmanaged<int, int*, void> DrawBuffers;
    public static delegate* unmanaged<int, void> ReadBuffer;
    public static delegate* unmanaged<int, int, int, int, int, int, int, int, int, int, void> BlitFramebuffer;
    public static delegate* unmanaged<int, int, int, int, int, int, void*, void> ReadPixels;
    public static delegate* unmanaged<int, uint> CreateShader;
    public static delegate* unmanaged<uint, int, byte**, int*, void> ShaderSource;
    public static delegate* unmanaged<uint, void> CompileShader, DeleteShader, LinkProgram, DeleteProgram;
    public static delegate* unmanaged<uint, int, int*, void> GetShaderiv, GetProgramiv;
    public static delegate* unmanaged<uint, int, int*, byte*, void> GetShaderInfoLog, GetProgramInfoLog;
    public static delegate* unmanaged<uint> CreateProgram;
    public static delegate* unmanaged<uint, uint, void> AttachShader;
    public static delegate* unmanaged<uint, uint, byte*, void> BindAttribLocation;
    public static delegate* unmanaged<uint, uint, int, int*, int*, int*, byte*, void> GetActiveUniform, GetActiveAttrib;
    public static delegate* unmanaged<uint, byte*, int> GetUniformLocation, GetAttribLocation;
    public static delegate* unmanaged<int, int, float*, void> Uniform1fv, Uniform2fv, Uniform3fv, Uniform4fv;
    public static delegate* unmanaged<int, int, int*, void> Uniform1iv, Uniform2iv, Uniform3iv, Uniform4iv;
    public static delegate* unmanaged<int, int, byte, float*, void> UniformMatrix3fv, UniformMatrix4fv;
    public static delegate* unmanaged<int, int, void> Uniform1i;
    public static delegate* unmanaged<uint, int, float*, void> GetUniformfv;
    public static delegate* unmanaged<int, uint*, void> GenSamplers, DeleteSamplers, GenQueries, DeleteQueries;
    public static delegate* unmanaged<uint, int, int, void> SamplerParameteri;
    public static delegate* unmanaged<uint, uint, void> BindSampler;
    public static delegate* unmanaged<uint, int, void> QueryCounter;
    public static delegate* unmanaged<uint, int, int*, void> GetQueryObjectiv;
    public static delegate* unmanaged<uint, int, ulong*, void> GetQueryObjectui64v;
    public static delegate* unmanaged<int, uint, int, byte*, void> PushDebugGroup;
    public static delegate* unmanaged<void> PopDebugGroup;
#pragma warning restore CS1591, CA2211

    private static bool _tried;

    /// <summary>Whether the core entry points the device needs were all found (loading them on first call).</summary>
    public static bool Available
    {
        get
        {
            if (!_tried) Load();
            return _core;
        }
    }

    /// <summary>Whether sampler objects are available (GL 3.3).</summary>
    public static bool HasSamplers => Available && GenSamplers != null && DeleteSamplers != null && SamplerParameteri != null && BindSampler != null;

    /// <summary>Whether timer queries are available (GL 3.3).</summary>
    public static bool HasTimerQueries =>
        Available && GenQueries != null && DeleteQueries != null && QueryCounter != null && GetQueryObjectiv != null && GetQueryObjectui64v != null;

    private static bool _core;

    /// <summary>Forgets the entry points (the context is gone); the next use loads them again.</summary>
    public static void Reset()
    {
        _tried = false;
        _core = false;
    }

    private static void Load()
    {
        _tried = true;
        try
        {
            if (Rlgl.GetVersion() < GlVersion.OpenGl33) return;
            Enable = (delegate* unmanaged<int, void>)Proc("glEnable");
            Disable = (delegate* unmanaged<int, void>)Proc("glDisable");
            IsEnabled = (delegate* unmanaged<int, byte>)Proc("glIsEnabled");
            GetIntegerv = (delegate* unmanaged<int, int*, void>)Proc("glGetIntegerv");
            GetBooleanv = (delegate* unmanaged<int, byte*, void>)Proc("glGetBooleanv");
            GetError = (delegate* unmanaged<int>)Proc("glGetError");
            BlendFuncSeparate = (delegate* unmanaged<int, int, int, int, void>)Proc("glBlendFuncSeparate");
            BlendEquationSeparate = (delegate* unmanaged<int, int, void>)Proc("glBlendEquationSeparate");
            DepthFuncFn = (delegate* unmanaged<int, void>)Proc("glDepthFunc");
            DepthMask = (delegate* unmanaged<byte, void>)Proc("glDepthMask");
            CullFace = (delegate* unmanaged<int, void>)Proc("glCullFace");
            FrontFace = (delegate* unmanaged<int, void>)Proc("glFrontFace");
            ColorMask = (delegate* unmanaged<byte, byte, byte, byte, void>)Proc("glColorMask");
            Scissor = (delegate* unmanaged<int, int, int, int, void>)Proc("glScissor");
            ViewportFn = (delegate* unmanaged<int, int, int, int, void>)Proc("glViewport");
            DepthRange = (delegate* unmanaged<double, double, void>)Proc("glDepthRange");
            ClearColor = (delegate* unmanaged<float, float, float, float, void>)Proc("glClearColor");
            ClearDepth = (delegate* unmanaged<double, void>)Proc("glClearDepth");
            Clear = (delegate* unmanaged<int, void>)Proc("glClear");
            ClearBufferfv = (delegate* unmanaged<int, int, float*, void>)Proc("glClearBufferfv");
            UseProgram = (delegate* unmanaged<uint, void>)Proc("glUseProgram");
            BindVertexArray = (delegate* unmanaged<uint, void>)Proc("glBindVertexArray");
            GenVertexArrays = (delegate* unmanaged<int, uint*, void>)Proc("glGenVertexArrays");
            DeleteVertexArrays = (delegate* unmanaged<int, uint*, void>)Proc("glDeleteVertexArrays");
            GenBuffers = (delegate* unmanaged<int, uint*, void>)Proc("glGenBuffers");
            DeleteBuffers = (delegate* unmanaged<int, uint*, void>)Proc("glDeleteBuffers");
            GenTextures = (delegate* unmanaged<int, uint*, void>)Proc("glGenTextures");
            DeleteTextures = (delegate* unmanaged<int, uint*, void>)Proc("glDeleteTextures");
            GenFramebuffers = (delegate* unmanaged<int, uint*, void>)Proc("glGenFramebuffers");
            DeleteFramebuffers = (delegate* unmanaged<int, uint*, void>)Proc("glDeleteFramebuffers");
            BindBuffer = (delegate* unmanaged<int, uint, void>)Proc("glBindBuffer");
            BindTexture = (delegate* unmanaged<int, uint, void>)Proc("glBindTexture");
            BindFramebuffer = (delegate* unmanaged<int, uint, void>)Proc("glBindFramebuffer");
            BufferData = (delegate* unmanaged<int, nint, void*, int, void>)Proc("glBufferData");
            BufferSubData = (delegate* unmanaged<int, nint, nint, void*, void>)Proc("glBufferSubData");
            VertexAttribPointer = (delegate* unmanaged<uint, int, int, byte, int, nint, void>)Proc("glVertexAttribPointer");
            EnableVertexAttribArray = (delegate* unmanaged<uint, void>)Proc("glEnableVertexAttribArray");
            DisableVertexAttribArray = (delegate* unmanaged<uint, void>)Proc("glDisableVertexAttribArray");
            VertexAttribDivisor = (delegate* unmanaged<uint, uint, void>)Proc("glVertexAttribDivisor");
            VertexAttrib4f = (delegate* unmanaged<uint, float, float, float, float, void>)Proc("glVertexAttrib4f");
            DrawArraysInstanced = (delegate* unmanaged<int, int, int, int, void>)Proc("glDrawArraysInstanced");
            DrawElementsInstancedBaseVertex = (delegate* unmanaged<int, int, int, nint, int, int, void>)Proc("glDrawElementsInstancedBaseVertex");
            ActiveTexture = (delegate* unmanaged<int, void>)Proc("glActiveTexture");
            TexImage2D = (delegate* unmanaged<int, int, int, int, int, int, int, int, void*, void>)Proc("glTexImage2D");
            TexImage2DMultisample = (delegate* unmanaged<int, int, int, int, int, byte, void>)Proc("glTexImage2DMultisample");
            TexSubImage2D = (delegate* unmanaged<int, int, int, int, int, int, int, int, void*, void>)Proc("glTexSubImage2D");
            TexParameteri = (delegate* unmanaged<int, int, int, void>)Proc("glTexParameteri");
            CompressedTexImage2D = (delegate* unmanaged<int, int, int, int, int, int, int, void*, void>)Proc("glCompressedTexImage2D"); // optional: BCn (M21)
            CompressedTexSubImage2D = (delegate* unmanaged<int, int, int, int, int, int, int, int, void*, void>)Proc("glCompressedTexSubImage2D");
            GetStringi = (delegate* unmanaged<int, uint, byte*>)Proc("glGetStringi");
            GetString = (delegate* unmanaged<int, byte*>)Proc("glGetString"); // optional: the device name for crash reports
            PixelStorei = (delegate* unmanaged<int, int, void>)Proc("glPixelStorei");
            GenerateMipmap = (delegate* unmanaged<int, void>)Proc("glGenerateMipmap");
            FramebufferTexture2D = (delegate* unmanaged<int, int, int, uint, int, void>)Proc("glFramebufferTexture2D");
            CheckFramebufferStatus = (delegate* unmanaged<int, int>)Proc("glCheckFramebufferStatus");
            DrawBuffers = (delegate* unmanaged<int, int*, void>)Proc("glDrawBuffers");
            ReadBuffer = (delegate* unmanaged<int, void>)Proc("glReadBuffer");
            BlitFramebuffer = (delegate* unmanaged<int, int, int, int, int, int, int, int, int, int, void>)Proc("glBlitFramebuffer");
            ReadPixels = (delegate* unmanaged<int, int, int, int, int, int, void*, void>)Proc("glReadPixels");
            CreateShader = (delegate* unmanaged<int, uint>)Proc("glCreateShader");
            ShaderSource = (delegate* unmanaged<uint, int, byte**, int*, void>)Proc("glShaderSource");
            CompileShader = (delegate* unmanaged<uint, void>)Proc("glCompileShader");
            DeleteShader = (delegate* unmanaged<uint, void>)Proc("glDeleteShader");
            LinkProgram = (delegate* unmanaged<uint, void>)Proc("glLinkProgram");
            DeleteProgram = (delegate* unmanaged<uint, void>)Proc("glDeleteProgram");
            GetShaderiv = (delegate* unmanaged<uint, int, int*, void>)Proc("glGetShaderiv");
            GetProgramiv = (delegate* unmanaged<uint, int, int*, void>)Proc("glGetProgramiv");
            GetShaderInfoLog = (delegate* unmanaged<uint, int, int*, byte*, void>)Proc("glGetShaderInfoLog");
            GetProgramInfoLog = (delegate* unmanaged<uint, int, int*, byte*, void>)Proc("glGetProgramInfoLog");
            CreateProgram = (delegate* unmanaged<uint>)Proc("glCreateProgram");
            AttachShader = (delegate* unmanaged<uint, uint, void>)Proc("glAttachShader");
            BindAttribLocation = (delegate* unmanaged<uint, uint, byte*, void>)Proc("glBindAttribLocation");
            GetActiveUniform = (delegate* unmanaged<uint, uint, int, int*, int*, int*, byte*, void>)Proc("glGetActiveUniform");
            GetActiveAttrib = (delegate* unmanaged<uint, uint, int, int*, int*, int*, byte*, void>)Proc("glGetActiveAttrib");
            GetUniformLocation = (delegate* unmanaged<uint, byte*, int>)Proc("glGetUniformLocation");
            GetAttribLocation = (delegate* unmanaged<uint, byte*, int>)Proc("glGetAttribLocation");
            Uniform1fv = (delegate* unmanaged<int, int, float*, void>)Proc("glUniform1fv");
            Uniform2fv = (delegate* unmanaged<int, int, float*, void>)Proc("glUniform2fv");
            Uniform3fv = (delegate* unmanaged<int, int, float*, void>)Proc("glUniform3fv");
            Uniform4fv = (delegate* unmanaged<int, int, float*, void>)Proc("glUniform4fv");
            Uniform1iv = (delegate* unmanaged<int, int, int*, void>)Proc("glUniform1iv");
            Uniform2iv = (delegate* unmanaged<int, int, int*, void>)Proc("glUniform2iv");
            Uniform3iv = (delegate* unmanaged<int, int, int*, void>)Proc("glUniform3iv");
            Uniform4iv = (delegate* unmanaged<int, int, int*, void>)Proc("glUniform4iv");
            UniformMatrix3fv = (delegate* unmanaged<int, int, byte, float*, void>)Proc("glUniformMatrix3fv");
            UniformMatrix4fv = (delegate* unmanaged<int, int, byte, float*, void>)Proc("glUniformMatrix4fv");
            Uniform1i = (delegate* unmanaged<int, int, void>)Proc("glUniform1i");
            GetUniformfv = (delegate* unmanaged<uint, int, float*, void>)Proc("glGetUniformfv"); // optional: the device self-test
            GenSamplers = (delegate* unmanaged<int, uint*, void>)Proc("glGenSamplers");
            DeleteSamplers = (delegate* unmanaged<int, uint*, void>)Proc("glDeleteSamplers");
            SamplerParameteri = (delegate* unmanaged<uint, int, int, void>)Proc("glSamplerParameteri");
            BindSampler = (delegate* unmanaged<uint, uint, void>)Proc("glBindSampler");
            GenQueries = (delegate* unmanaged<int, uint*, void>)Proc("glGenQueries");
            DeleteQueries = (delegate* unmanaged<int, uint*, void>)Proc("glDeleteQueries");
            QueryCounter = (delegate* unmanaged<uint, int, void>)Proc("glQueryCounter");
            GetQueryObjectiv = (delegate* unmanaged<uint, int, int*, void>)Proc("glGetQueryObjectiv");
            GetQueryObjectui64v = (delegate* unmanaged<uint, int, ulong*, void>)Proc("glGetQueryObjectui64v");
            PushDebugGroup = (delegate* unmanaged<int, uint, int, byte*, void>)Proc("glPushDebugGroup");
            PopDebugGroup = (delegate* unmanaged<void>)Proc("glPopDebugGroup");

            _core = Enable != null && Disable != null && IsEnabled != null && GetIntegerv != null && GetBooleanv != null && GetError != null
                && BlendFuncSeparate != null && BlendEquationSeparate != null && DepthFuncFn != null && DepthMask != null && CullFace != null
                && FrontFace != null && ColorMask != null && Scissor != null && ViewportFn != null && DepthRange != null && ClearColor != null
                && ClearDepth != null && Clear != null && ClearBufferfv != null && UseProgram != null && BindVertexArray != null && GenVertexArrays != null
                && DeleteVertexArrays != null && GenBuffers != null && DeleteBuffers != null && GenTextures != null && DeleteTextures != null
                && GenFramebuffers != null && DeleteFramebuffers != null && BindBuffer != null && BindTexture != null && BindFramebuffer != null
                && BufferData != null && BufferSubData != null && VertexAttribPointer != null && EnableVertexAttribArray != null
                && DisableVertexAttribArray != null && VertexAttribDivisor != null && VertexAttrib4f != null && DrawArraysInstanced != null
                && DrawElementsInstancedBaseVertex != null && ActiveTexture != null && TexImage2D != null && TexImage2DMultisample != null
                && TexSubImage2D != null && TexParameteri != null && PixelStorei != null && GenerateMipmap != null && FramebufferTexture2D != null
                && CheckFramebufferStatus != null && DrawBuffers != null && ReadBuffer != null && BlitFramebuffer != null && ReadPixels != null
                && CreateShader != null && ShaderSource != null && CompileShader != null && DeleteShader != null && LinkProgram != null
                && DeleteProgram != null && GetShaderiv != null && GetProgramiv != null && GetShaderInfoLog != null && GetProgramInfoLog != null
                && CreateProgram != null && AttachShader != null && BindAttribLocation != null && GetActiveUniform != null
                && GetActiveAttrib != null && GetUniformLocation != null && GetAttribLocation != null && Uniform1fv != null && Uniform2fv != null
                && Uniform3fv != null && Uniform4fv != null && Uniform1iv != null && Uniform2iv != null && Uniform3iv != null && Uniform4iv != null
                && UniformMatrix3fv != null && UniformMatrix4fv != null && Uniform1i != null;
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            _core = false;
        }
    }

    /// <summary>Whether compressed texture uploads are available (GL 1.3 entry points; always on a GL 3.3 driver).</summary>
    public static bool HasCompressedUploads => Available && CompressedTexImage2D != null && CompressedTexSubImage2D != null;

    /// <summary>The context's extension names (<c>glGetStringi(GL_EXTENSIONS, i)</c>), read once when the device is created; empty without GL.</summary>
    public static HashSet<string> ExtensionNames()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (!Available || GetStringi == null) return names;
        var count = GetInt(NumExtensions);
        for (var i = 0; i < count; i++)
            if (Marshal.PtrToStringUTF8((nint)GetStringi(Extensions, (uint)i)) is { Length: > 0 } name) names.Add(name);
        return names;
    }

    /// <summary><c>glGetIntegerv(name)</c>, or 0 when GL isn't available.</summary>
    public static int GetInt(int name)
    {
        if (!Available) return 0;
        var value = 0;
        GetIntegerv(name, &value);
        return value;
    }

    /// <summary><c>glGetString(name)</c> as text; null without GL or when the driver returns nothing.</summary>
    public static string? Text(int name) =>
        Available && GetString != null ? Marshal.PtrToStringUTF8((nint)GetString(name)) : null;

    /// <summary>Resolves one GL entry point by name, or null.</summary>
    public static void* Proc(string name)
    {
        var bytes = stackalloc sbyte[64];
        var n = 0;
        foreach (var c in name) bytes[n++] = (sbyte)c;
        bytes[n] = 0;
        // GLFW's lookup first: it finds the GL 1.x entry points too, which wglGetProcAddress (behind rlgl on Windows)
        // doesn't. rlgl's loader is the fallback (a raylib build without GLFW).
        _glfw ??= ResolveGlfw();
        void* address = null;
        if (_glfw != 0) address = ((delegate* unmanaged<sbyte*, void*>)_glfw)(bytes);
        if (!Usable(address)) address = Rlgl.GetProcAddress(bytes);
        return Usable(address) ? address : null;
    }

    private static nint? _glfw;

    private static nint ResolveGlfw() =>
        NativeLibrary.TryLoad("raylib", typeof(Raylib_cs.Raylib).Assembly, null, out var lib)
        && NativeLibrary.TryGetExport(lib, "glfwGetProcAddress", out var glfw) ? glfw : 0;

    // wglGetProcAddress may return 1, 2, 3 or -1 instead of null for functions it doesn't serve.
    private static bool Usable(void* address) => (nint)address is not (0 or 1 or 2 or 3 or -1);
}
