using System.Globalization;
using System.Runtime.InteropServices;
using BoardPrototype.Core;

namespace BoardPrototype.Desktop;

/// <summary>Platform check owned by the macOS status item adapter.</summary>
internal interface IMacStatusPlatform
{
    bool IsMacOS { get; }
}

/// <summary>Uses the runtime operating system check for the status item adapter.</summary>
internal sealed class SystemMacStatusPlatform : IMacStatusPlatform
{
    public bool IsMacOS => OperatingSystem.IsMacOS();
}

/// <summary>A CoreGraphics rect passed by value to Objective-C methods.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct MacRect
{
    public MacRect(double x, double y, double width, double height)
    {
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    public readonly double X;

    public readonly double Y;

    public readonly double Width;

    public readonly double Height;
}

/// <summary>A CoreGraphics size passed by value to Objective-C methods.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct MacSize
{
    public MacSize(double width, double height)
    {
        Width = width;
        Height = height;
    }

    public double Width { get; }

    public double Height { get; }
}

/// <summary>
/// Owned Objective-C runtime surface. Every member is a delegate bound directly
/// to an extern method group (or a managed function-pointer conversion), so the
/// adapter has no macOS target framework and all of its logic can be exercised
/// through a recording delegate implementation.
/// </summary>
internal sealed class MacObjcApi
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr GetClassDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr SelectorDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr AllocateClassDelegate(
        IntPtr superclass,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate byte AddMethodDelegate(
        IntPtr cls,
        IntPtr selector,
        IntPtr implementation,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void RegisterClassDelegate(IntPtr cls);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void DisposeClassDelegate(IntPtr cls);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr CreateInstanceDelegate(IntPtr cls, nuint extraBytes);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr FunctionPointerDelegate(Delegate callback);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr AutoreleasePoolPushDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void AutoreleasePoolPopDelegate(IntPtr pool);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr RetainCgColorDelegate(IntPtr color);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ReleaseCgColorDelegate(IntPtr color);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr SendPtr0Delegate(IntPtr receiver, IntPtr selector);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr SendPtr1Delegate(IntPtr receiver, IntPtr selector, IntPtr arg);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr SendPtr2Delegate(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr SendPtr3Delegate(
        IntPtr receiver,
        IntPtr selector,
        IntPtr arg1,
        IntPtr arg2,
        IntPtr arg3);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr SendPtrDoubleDelegate(IntPtr receiver, IntPtr selector, double value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr SendPtrCStringDelegate(
        IntPtr receiver,
        IntPtr selector,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr SendPtrRectDelegate(IntPtr receiver, IntPtr selector, MacRect rect);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr SendPtrSizeDelegate(IntPtr receiver, IntPtr selector, MacSize size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr SendPtrRectDoubleDoubleDelegate(
        IntPtr receiver,
        IntPtr selector,
        MacRect rect,
        double arg1,
        double arg2);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr SendPtrDoubleDoubleDelegate(
        IntPtr receiver,
        IntPtr selector,
        double arg1,
        double arg2);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr SendPtr4DoubleDelegate(
        IntPtr receiver,
        IntPtr selector,
        double arg1,
        double arg2,
        double arg3,
        double arg4);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate byte SendBoolPtrDelegate(IntPtr receiver, IntPtr selector, IntPtr arg);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate byte SendBool0Delegate(IntPtr receiver, IntPtr selector);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void SendVoid0Delegate(IntPtr receiver, IntPtr selector);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void SendVoid1Delegate(IntPtr receiver, IntPtr selector, IntPtr arg);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void SendVoidLongDelegate(IntPtr receiver, IntPtr selector, nint value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void SendVoidBoolDelegate(IntPtr receiver, IntPtr selector, byte value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void SendVoidDoubleDelegate(IntPtr receiver, IntPtr selector, double value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void SendVoidSizeDelegate(IntPtr receiver, IntPtr selector, MacSize size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void SendVoidRectDelegate(IntPtr receiver, IntPtr selector, MacRect rect);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void SendVoidRectPtrLongDelegate(
        IntPtr receiver,
        IntPtr selector,
        MacRect rect,
        IntPtr view,
        nint edge);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void SendVoidSelPtrDoubleDelegate(
        IntPtr receiver,
        IntPtr selector,
        IntPtr argumentSelector,
        IntPtr argument,
        double delay);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr SendPtrRectLongPtrPtrDelegate(
        IntPtr receiver,
        IntPtr selector,
        MacRect rect,
        nint options,
        IntPtr owner,
        IntPtr userInfo);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate MacRect SendRect0Delegate(IntPtr receiver, IntPtr selector);

    [StructLayout(LayoutKind.Sequential)]
    internal struct MacObjcSuper
    {
        public IntPtr Receiver;
        public IntPtr SuperClass;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void SendVoid1SuperDelegate(
        ref MacObjcSuper super,
        IntPtr selector,
        IntPtr arg);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void SendVoidPtrLongDoubleDelegate(
        IntPtr receiver,
        IntPtr selector,
        IntPtr pattern,
        nint count,
        double phase);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void SendVoidDoubleDoubleDelegate(
        IntPtr receiver,
        IntPtr selector,
        double arg1,
        double arg2);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void SendVoid5DoubleDelegate(
        IntPtr receiver,
        IntPtr selector,
        double arg1,
        double arg2,
        double arg3,
        double arg4,
        double arg5);

    public GetClassDelegate GetClass { get; init; } = GetClassNative;

    public SelectorDelegate Selector { get; init; } = SelectorNative;

    public AllocateClassDelegate AllocateClass { get; init; } = AllocateClassNative;

    public AddMethodDelegate AddMethod { get; init; } = AddMethodNative;

    public RegisterClassDelegate RegisterClass { get; init; } = RegisterClassNative;

    public DisposeClassDelegate DisposeClass { get; init; } = DisposeClassNative;

    public CreateInstanceDelegate CreateInstance { get; init; } = CreateInstanceNative;

    public FunctionPointerDelegate GetFunctionPointer { get; init; } =
        static callback => Marshal.GetFunctionPointerForDelegate(callback);

    public AutoreleasePoolPushDelegate AutoreleasePoolPush { get; init; } = AutoreleasePoolPushNative;

    public AutoreleasePoolPopDelegate AutoreleasePoolPop { get; init; } = AutoreleasePoolPopNative;

    public RetainCgColorDelegate RetainCgColor { get; init; } = RetainCgColorNative;

    public ReleaseCgColorDelegate ReleaseCgColor { get; init; } = ReleaseCgColorNative;

    public SendPtr0Delegate SendPtr0 { get; init; } = SendPtr0Native;

    public SendPtr1Delegate SendPtr1 { get; init; } = SendPtr1Native;

    public SendPtr2Delegate SendPtr2 { get; init; } = SendPtr2Native;

    public SendPtr3Delegate SendPtr3 { get; init; } = SendPtr3Native;

    public SendPtrDoubleDelegate SendPtrDouble { get; init; } = SendPtrDoubleNative;

    public SendPtrCStringDelegate SendPtrCString { get; init; } = SendPtrCStringNative;

    public SendPtrRectDelegate SendPtrRect { get; init; } = SendPtrRectNative;

    public SendPtrSizeDelegate SendPtrSize { get; init; } = SendPtrSizeNative;

    public SendPtrRectDoubleDoubleDelegate SendPtrRectDoubleDouble { get; init; } =
        SendPtrRectDoubleDoubleNative;

    public SendPtrDoubleDoubleDelegate SendPtrDoubleDouble { get; init; } =
        SendPtrDoubleDoubleNative;

    public SendPtr4DoubleDelegate SendPtr4Double { get; init; } = SendPtr4DoubleNative;

    public SendBoolPtrDelegate SendBoolPtr { get; init; } = SendBoolPtrNative;

    public SendBool0Delegate SendBool0 { get; init; } = SendBool0Native;

    public SendVoid0Delegate SendVoid0 { get; init; } = SendVoid0Native;

    public SendVoid1Delegate SendVoid1 { get; init; } = SendVoid1Native;

    public SendVoidLongDelegate SendVoidLong { get; init; } = SendVoidLongNative;

    public SendVoidBoolDelegate SendVoidBool { get; init; } = SendVoidBoolNative;

    public SendVoidDoubleDelegate SendVoidDouble { get; init; } = SendVoidDoubleNative;

    public SendVoidSizeDelegate SendVoidSize { get; init; } = SendVoidSizeNative;

    public SendVoidRectDelegate SendVoidRect { get; init; } = SendVoidRectNative;

    public SendVoidRectPtrLongDelegate SendVoidRectPtrLong { get; init; } = SendVoidRectPtrLongNative;

    public SendVoidSelPtrDoubleDelegate SendVoidSelPtrDouble { get; init; } =
        SendVoidSelPtrDoubleNative;

    public SendPtrRectLongPtrPtrDelegate SendPtrRectLongPtrPtr { get; init; } =
        SendPtrRectLongPtrPtrNative;

    public SendRect0Delegate SendRect0 { get; init; } = SendRect0Native;

    public SendVoid1SuperDelegate SendVoid1Super { get; init; } = SendVoid1SuperNative;

    public SendVoidPtrLongDoubleDelegate SendVoidPtrLongDouble { get; init; } =
        SendVoidPtrLongDoubleNative;

    public SendVoidDoubleDoubleDelegate SendVoidDoubleDouble { get; init; } =
        SendVoidDoubleDoubleNative;

    public SendVoid5DoubleDelegate SendVoid5Double { get; init; } = SendVoid5DoubleNative;

    public static MacObjcApi Platform() => new()
    {
        SendRect0 = SelectSendRect0(RuntimeInformation.ProcessArchitecture == Architecture.X64),
    };

    internal static SendRect0Delegate SelectSendRect0(bool isIntelX64) =>
        isIntelX64 ? SendRect0StretNative : SendRect0Native;

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_getClass", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern IntPtr GetClassNative([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern IntPtr SelectorNative([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_allocateClassPair", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern IntPtr AllocateClassNative(
        IntPtr superclass,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "class_addMethod", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern byte AddMethodNative(
        IntPtr cls,
        IntPtr selector,
        IntPtr implementation,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_registerClassPair", CallingConvention = CallingConvention.Cdecl)]
    private static extern void RegisterClassNative(IntPtr cls);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_disposeClassPair", CallingConvention = CallingConvention.Cdecl)]
    private static extern void DisposeClassNative(IntPtr cls);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "class_createInstance", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr CreateInstanceNative(IntPtr cls, nuint extraBytes);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_autoreleasePoolPush", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr AutoreleasePoolPushNative();

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_autoreleasePoolPop", CallingConvention = CallingConvention.Cdecl)]
    private static extern void AutoreleasePoolPopNative(IntPtr pool);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGColorRetain", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr RetainCgColorNative(IntPtr color);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGColorRelease", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ReleaseCgColorNative(IntPtr color);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SendPtr0Native(IntPtr receiver, IntPtr selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SendPtr1Native(IntPtr receiver, IntPtr selector, IntPtr arg);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SendPtr2Native(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SendPtr3Native(
        IntPtr receiver,
        IntPtr selector,
        IntPtr arg1,
        IntPtr arg2,
        IntPtr arg3);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SendPtrDoubleNative(IntPtr receiver, IntPtr selector, double value);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern IntPtr SendPtrCStringNative(
        IntPtr receiver,
        IntPtr selector,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SendPtrRectNative(IntPtr receiver, IntPtr selector, MacRect rect);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SendPtrSizeNative(IntPtr receiver, IntPtr selector, MacSize size);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SendPtrRectDoubleDoubleNative(
        IntPtr receiver,
        IntPtr selector,
        MacRect rect,
        double arg1,
        double arg2);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SendPtrDoubleDoubleNative(
        IntPtr receiver,
        IntPtr selector,
        double arg1,
        double arg2);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SendPtr4DoubleNative(
        IntPtr receiver,
        IntPtr selector,
        double arg1,
        double arg2,
        double arg3,
        double arg4);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern byte SendBoolPtrNative(IntPtr receiver, IntPtr selector, IntPtr arg);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern byte SendBool0Native(IntPtr receiver, IntPtr selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SendVoid0Native(IntPtr receiver, IntPtr selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SendVoid1Native(IntPtr receiver, IntPtr selector, IntPtr arg);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SendVoidLongNative(IntPtr receiver, IntPtr selector, nint value);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SendVoidBoolNative(IntPtr receiver, IntPtr selector, byte value);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SendVoidDoubleNative(IntPtr receiver, IntPtr selector, double value);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SendVoidSizeNative(IntPtr receiver, IntPtr selector, MacSize size);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SendVoidRectNative(IntPtr receiver, IntPtr selector, MacRect rect);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SendVoidRectPtrLongNative(
        IntPtr receiver,
        IntPtr selector,
        MacRect rect,
        IntPtr view,
        nint edge);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SendVoidSelPtrDoubleNative(
        IntPtr receiver,
        IntPtr selector,
        IntPtr argumentSelector,
        IntPtr argument,
        double delay);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SendPtrRectLongPtrPtrNative(
        IntPtr receiver,
        IntPtr selector,
        MacRect rect,
        nint options,
        IntPtr owner,
        IntPtr userInfo);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern MacRect SendRect0Native(IntPtr receiver, IntPtr selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend_stret", CallingConvention = CallingConvention.Cdecl)]
    private static extern MacRect SendRect0StretNative(IntPtr receiver, IntPtr selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSendSuper", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SendVoid1SuperNative(
        ref MacObjcSuper super,
        IntPtr selector,
        IntPtr arg);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SendVoidPtrLongDoubleNative(
        IntPtr receiver,
        IntPtr selector,
        IntPtr pattern,
        nint count,
        double phase);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SendVoidDoubleDoubleNative(
        IntPtr receiver,
        IntPtr selector,
        double arg1,
        double arg2);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SendVoid5DoubleNative(
        IntPtr receiver,
        IntPtr selector,
        double arg1,
        double arg2,
        double arg3,
        double arg4,
        double arg5);
}

/// <summary>
/// macOS AppKit status item and popover adapter. It renders the platform-neutral
/// status view model through the owned Objective-C API, routes user actions back
/// through the installed callback, and releases every retained native object on
/// disposal. It is an inert no-op on operating systems other than macOS.
/// </summary>
internal sealed class MacStatusItemAdapter : IStatusItemPort
{
    private const double DefaultPopoverWidth = 360;
    private const double NarrowPopoverWidth = 320;
    private const double NarrowScreenThreshold = 900;
    private const double Padding = 16;
    private const double DefaultContentWidth = DefaultPopoverWidth - (Padding * 2);
    private const double GroupGap = 12;
    private const double InnerGap = 8;
    private const double ButtonHeight = 40;
    private const double SkeletonHeight = 56;
    private const double StatusItemWidth = 44;
    private const string OpenBoardAction = "openBoardAction:";
    private const string RefreshAction = "refreshAction:";
    private static readonly string[] StatLabels = ["Ready", "In progress", "Review", "Blocked"];

    private readonly IMacStatusPlatform platform;
    private readonly MacObjcApi api;
    private readonly List<Delegate> rootedCallbacks = [];
    private readonly Dictionary<IntPtr, ButtonStyle> buttons = [];
    private readonly Dictionary<IntPtr, Action> drawHandlers = [];
    private readonly List<(IntPtr Path, IntPtr Color)> dashedResources = [];

    private bool installed;
    private Action<BoardStatusAction>? onAction;
    private BoardStatusItemView? currentView;
    private IntPtr buttonClass;
    private IntPtr targetClass;
    private IntPtr drawViewClass;
    private IntPtr target;
    private IntPtr statusItem;
    private IntPtr statusButton;
    private IntPtr popover;
    private IntPtr popoverController;
    private IntPtr contentView;
    private IntPtr openButton;
    private IntPtr refreshButton;
    private bool popoverShown;
    private string? focusedAction;
    private double layoutPopoverWidth = DefaultPopoverWidth;
    private double layoutContentWidth = DefaultContentWidth;
    private bool layoutDark;

    internal MacStatusItemAdapter(
        IMacStatusPlatform platform,
        MacObjcApi api)
    {
        this.platform = platform;
        this.api = api;
    }

    public bool IsInstalled => installed;

    internal IntPtr StatusItemHandle => statusItem;

    internal IntPtr StatusButtonHandle => statusButton;

    internal IntPtr PopoverHandle => popover;

    internal IntPtr ContentViewHandle => contentView;

    internal IntPtr OpenButtonHandle => openButton;

    internal IntPtr RefreshButtonHandle => refreshButton;

    internal IntPtr OpenRingHandle =>
        openButton != IntPtr.Zero && buttons.TryGetValue(openButton, out ButtonStyle? open) ? open.Ring : IntPtr.Zero;

    internal IntPtr RefreshRingHandle =>
        refreshButton != IntPtr.Zero && buttons.TryGetValue(refreshButton, out ButtonStyle? refresh) ? refresh.Ring : IntPtr.Zero;

    public static MacStatusItemAdapter CreateDefault() =>
        new(new SystemMacStatusPlatform(), MacObjcApi.Platform());

    public bool TryInstall(Action<BoardStatusAction> onAction)
    {
        ArgumentNullException.ThrowIfNull(onAction);
        if (!platform.IsMacOS)
        {
            return false;
        }

        if (installed)
        {
            return true;
        }

        this.onAction = onAction;
        IntPtr pool = api.AutoreleasePoolPush();
        try
        {
            buttonClass = api.AllocateClass(api.GetClass("NSButton"), $"FleetPopoverButton_{GetHashCode():x}");
            if (buttonClass == IntPtr.Zero)
            {
                AbortInstall();
                return false;
            }

            AddCallback("becomeFirstResponder", buttonClass, new ObjcBoolCallback(HandleBecomeFirstResponder), "c@:");
            AddCallback("resignFirstResponder", buttonClass, new ObjcBoolCallback(HandleResignFirstResponder), "c@:");
            AddCallback("mouseEntered:", buttonClass, new ObjcCallback(HandleMouseEntered), "v@:@");
            AddCallback("mouseExited:", buttonClass, new ObjcCallback(HandleMouseExited), "v@:@");
            AddCallback("mouseDown:", buttonClass, new ObjcCallback(HandleMouseDown), "v@:@");
            api.RegisterClass(buttonClass);
            drawViewClass = api.AllocateClass(api.GetClass("NSView"), $"FleetDrawView_{GetHashCode():x}");
            if (drawViewClass == IntPtr.Zero)
            {
                AbortInstall();
                return false;
            }

            AddCallback(
                "drawRect:",
                drawViewClass,
                new ObjcRectCallback(HandleDrawRect),
                "v@:{CGRect={CGPoint=dd}{CGSize=dd}}");
            api.RegisterClass(drawViewClass);
            targetClass = api.AllocateClass(api.GetClass("NSObject"), $"FleetBoardStatusTarget_{GetHashCode():x}");
            if (targetClass == IntPtr.Zero)
            {
                AbortInstall();
                return false;
            }

            AddCallback("togglePopover:", new ObjcCallback(HandleToggle));
            AddCallback("openBoardAction:", new ObjcCallback(HandleOpenBoard));
            AddCallback("refreshAction:", new ObjcCallback(HandleRefresh));
            AddCallback("popoverDidClose:", new ObjcCallback(HandlePopoverDidClose));
            api.RegisterClass(targetClass);
            target = api.CreateInstance(targetClass, 0);
            if (target == IntPtr.Zero)
            {
                AbortInstall();
                return false;
            }

            IntPtr statusBar = api.SendPtr0(api.GetClass("NSStatusBar"), Sel("systemStatusBar"));
            statusItem = api.SendPtrDouble(statusBar, Sel("statusItemWithLength:"), StatusItemWidth);
            if (statusItem == IntPtr.Zero)
            {
                AbortInstall();
                return false;
            }

            _ = api.SendPtr0(statusItem, Sel("retain"));
            statusButton = api.SendPtr0(statusItem, Sel("button"));
            api.SendVoidLong(statusButton, Sel("setImagePosition:"), 1);
            api.SendVoid1(statusButton, Sel("setTarget:"), target);
            api.SendVoid1(statusButton, Sel("setAction:"), Sel("togglePopover:"));
            installed = true;
            return true;
        }
        finally
        {
            api.AutoreleasePoolPop(pool);
        }
    }

    public void Show(BoardStatusItemView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        currentView = view;
        if (!installed)
        {
            return;
        }

        IntPtr pool = api.AutoreleasePoolPush();
        try
        {
            ApplyIndicator(view);
            if (popoverShown)
            {
                RebuildPopoverContent(view);
            }
        }
        finally
        {
            api.AutoreleasePoolPop(pool);
        }
    }

    public void Dispose()
    {
        if (statusItem != IntPtr.Zero)
        {
            IntPtr statusBar = api.SendPtr0(api.GetClass("NSStatusBar"), Sel("systemStatusBar"));
            api.SendVoid1(statusBar, Sel("removeStatusItem:"), statusItem);
        }

        if (popover != IntPtr.Zero)
        {
            api.SendVoidBool(popover, Sel("setAnimates:"), 0);
            api.SendVoid1(
                api.GetClass("NSObject"),
                Sel("cancelPreviousPerformRequestsWithTarget:"),
                popover);
            if (popoverShown)
            {
                ClosePopoverNow();
                popoverShown = false;
            }

            api.SendVoid1(popover, Sel("setDelegate:"), IntPtr.Zero);
        }

        ReleaseIfNeeded(ref popoverController);
        ReleaseIfNeeded(ref popover);
        ReleaseIfNeeded(ref statusItem);
        statusButton = IntPtr.Zero;
        contentView = IntPtr.Zero;
        openButton = IntPtr.Zero;
        refreshButton = IntPtr.Zero;
        focusedAction = null;
        if (target != IntPtr.Zero)
        {
            api.SendVoid1(
                api.GetClass("NSObject"),
                Sel("cancelPreviousPerformRequestsWithTarget:"),
                target);
        }

        AbortInstall();
        installed = false;
    }

    private static int TextLineCount(string text, double width, double fontSize)
    {
        int charactersPerLine = Math.Max(1, (int)(width / (fontSize * 0.5)));
        return Math.Max(1, (int)Math.Ceiling(text.Length / (double)charactersPerLine));
    }

    private static double TextHeight(string text, double width, double lineHeight, double fontSize) =>
        TextLineCount(text, width, fontSize) * lineHeight;

    private static double StatLabelHeight(string text, double width)
    {
        double effectiveWidth = Math.Max(1, width - 4);
        int maxCharacters = Math.Max(1, (int)(effectiveWidth / (12 * 0.54)));
        int lines = Math.Max(1, (text.Length + maxCharacters - 1) / maxCharacters);
        return lines * 18;
    }

    private static double TextWidth(string text, double fontSize) =>
        text.Length * fontSize * 0.56;

    private IntPtr Sel(string name) => api.Selector(name);

    private IntPtr Text(string value) =>
        api.SendPtrCString(api.GetClass("NSString"), Sel("stringWithUTF8String:"), value);

    private IntPtr Rgb(double red, double green, double blue, double alpha = 1) =>
        api.SendPtr4Double(
            api.GetClass("NSColor"),
            Sel("colorWithSRGBRed:green:blue:alpha:"),
            red / 255.0,
            green / 255.0,
            blue / 255.0,
            alpha);

    private bool IsDarkAppearance()
    {
        IntPtr app = api.SendPtr0(api.GetClass("NSApplication"), Sel("sharedApplication"));
        IntPtr appearance = api.SendPtr0(app, Sel("effectiveAppearance"));
        IntPtr name = api.SendPtr0(appearance, Sel("name"));
        return api.SendBoolPtr(name, Sel("isEqualToString:"), Text("NSAppearanceNameDarkAqua")) != 0 ||
            api.SendBoolPtr(name, Sel("isEqualToString:"), Text("NSAppearanceNameVibrantDark")) != 0;
    }

    private Palette CreatePalette(bool dark)
    {
        if (dark)
        {
            return new Palette(
                Panel: Rgb(16, 22, 31),
                Raised: Rgb(25, 32, 42),
                Hover: Rgb(33, 41, 53),
                Inset: Rgb(4, 7, 14),
                BorderSubtle: Rgb(53, 62, 74),
                FocusRing: Rgb(106, 191, 255),
                TextBase: Rgb(234, 239, 245),
                TextWeak: Rgb(181, 191, 203),
                TextMuted: Rgb(148, 160, 174),
                Accent: Rgb(0, 97, 216),
                StatusInfo: Rgb(111, 200, 255),
                StatusSuccess: Rgb(124, 221, 147),
                StatusDanger: Rgb(255, 141, 143),
                StatusWarn: Rgb(250, 197, 71),
                StatusNeutral: Rgb(181, 191, 203),
                StatusInfoBg: Rgb(14, 44, 63),
                StatusSuccessBg: Rgb(21, 48, 27),
                StatusDangerBg: Rgb(66, 27, 28),
                StatusWarnBg: Rgb(52, 39, 7),
                StatusOnFill: Rgb(4, 7, 14),
                Clear: Rgb(0, 0, 0, 0));
        }

        return new Palette(
            Panel: Rgb(255, 255, 255),
            Raised: Rgb(255, 255, 255),
            Hover: Rgb(234, 239, 245),
            Inset: Rgb(234, 239, 245),
            BorderSubtle: Rgb(208, 216, 225),
            FocusRing: Rgb(0, 86, 197),
            TextBase: Rgb(18, 27, 40),
            TextWeak: Rgb(66, 78, 94),
            TextMuted: Rgb(88, 100, 116),
            Accent: Rgb(0, 91, 210),
            StatusInfo: Rgb(0, 95, 173),
            StatusSuccess: Rgb(20, 109, 52),
            StatusDanger: Rgb(158, 44, 44),
            StatusWarn: Rgb(132, 75, 0),
            StatusNeutral: Rgb(66, 78, 94),
            StatusInfoBg: Rgb(226, 240, 255),
            StatusSuccessBg: Rgb(227, 244, 230),
            StatusDangerBg: Rgb(252, 234, 232),
            StatusWarnBg: Rgb(246, 238, 220),
            StatusOnFill: Rgb(255, 255, 255),
            Clear: Rgb(0, 0, 0, 0));
    }

    private static (IntPtr Background, IntPtr Foreground) StatusColors(
        BoardStatusItemState state,
        Palette palette) => state switch
        {
            BoardStatusItemState.Running or BoardStatusItemState.Empty => (
                palette.StatusSuccessBg,
                palette.StatusSuccess),
            BoardStatusItemState.Paused => (palette.StatusWarnBg, palette.StatusWarn),
            BoardStatusItemState.Error => (palette.StatusDangerBg, palette.StatusDanger),
            BoardStatusItemState.Loading => (palette.StatusInfoBg, palette.StatusInfo),
            BoardStatusItemState.NoFleetOpen => (palette.Inset, palette.TextWeak),
            _ => (palette.Inset, palette.TextWeak),
        };

    private IntPtr CreateSurface(
        double width,
        double height,
        IntPtr fill,
        double cornerRadius,
        IntPtr border = default,
        double borderWidth = 0)
    {
        IntPtr view = api.SendPtrRect(
            api.SendPtr0(api.GetClass("NSView"), Sel("alloc")),
            Sel("initWithFrame:"),
            new MacRect(0, 0, width, height));
        api.SendVoidBool(view, Sel("setWantsLayer:"), 1);
        IntPtr layer = api.SendPtr0(view, Sel("layer"));
        api.SendVoid1(layer, Sel("setBackgroundColor:"), api.SendPtr0(fill, Sel("CGColor")));
        api.SendVoidDouble(layer, Sel("setCornerRadius:"), cornerRadius);
        if (border != IntPtr.Zero && borderWidth > 0)
        {
            api.SendVoid1(layer, Sel("setBorderColor:"), api.SendPtr0(border, Sel("CGColor")));
            api.SendVoidDouble(layer, Sel("setBorderWidth:"), borderWidth);
        }

        return view;
    }

    private IntPtr CreateLabel(
        string text,
        double fontSize,
        bool bold,
        bool wrapping,
        IntPtr color,
        nint alignment = 0,
        bool monospaced = false)
    {
        string selectorName = wrapping ? "wrappingLabelWithString:" : "labelWithString:";
        IntPtr label = api.SendPtr1(api.GetClass("NSTextField"), Sel(selectorName), Text(text));
        string fontSelector = monospaced ? "monospacedSystemFontOfSize:weight:" : "systemFontOfSize:weight:";
        IntPtr font = api.SendPtrDoubleDouble(
            api.GetClass("NSFont"),
            Sel(fontSelector),
            fontSize,
            bold ? 0.3 : 0.0);
        api.SendVoid1(label, Sel("setFont:"), font);
        api.SendVoid1(label, Sel("setTextColor:"), color);
        api.SendVoidLong(label, Sel("setAlignment:"), alignment);
        if (!wrapping)
        {
            IntPtr cell = api.SendPtr0(label, Sel("cell"));
            api.SendVoidLong(cell, Sel("setLineBreakMode:"), 4);
        }

        return label;
    }

    private void AddLocal(
        IntPtr parent,
        IntPtr child,
        double x,
        double top,
        double width,
        double height,
        double parentHeight,
        bool owned)
    {
        double bottom = parentHeight - top - height;
        api.SendVoidRect(child, Sel("setFrame:"), new MacRect(x, bottom, width, height));
        api.SendVoid1(parent, Sel("addSubview:"), child);
        if (owned)
        {
            api.SendVoid0(child, Sel("release"));
        }
    }

    private IntPtr CreateStatusImage(BoardStatusGlyph glyph)
    {
        IntPtr image = api.SendPtrSize(
            api.SendPtr0(api.GetClass("NSImage"), Sel("alloc")),
            Sel("initWithSize:"),
            new MacSize(32, 18));
        api.SendVoid0(image, Sel("lockFocus"));
        IntPtr ink = Rgb(0, 0, 0);
        api.SendVoid0(ink, Sel("setFill"));
        api.SendVoid0(ink, Sel("setStroke"));
        DrawFleetMarkInImage(0, 1);
        DrawIndicatorInImage(glyph);
        api.SendVoid0(image, Sel("unlockFocus"));
        return image;
    }

    private void DrawFleetMarkInImage(double originX, double originY)
    {
        (double X, double Top, double Width, double Height)[] bars =
        [
            (1, 3, 2.5, 10),
            (5, 1.5, 2.5, 11.5),
            (9, 4, 2.5, 9),
            (13, 2, 2, 11),
        ];
        foreach ((double x, double top, double width, double height) in bars)
        {
            double bottom = originY + 16 - top - height;
            FillRoundedRect(originX + x, bottom, width, height, 1);
        }
    }

    private void DrawIndicatorInImage(BoardStatusGlyph glyph)
    {
        const double left = 20;
        const double bottom = 3;
        switch (glyph)
        {
            case BoardStatusGlyph.FilledCircle:
                FillOval(left + 2, bottom + 2, 8, 8);
                break;
            case BoardStatusGlyph.Dot:
                FillRoundedRect(left + 3, bottom + 3, 6, 6, 1.5);
                break;
            case BoardStatusGlyph.HollowRing:
                StrokeOval(left + 2, bottom + 2, 8, 8, 2);
                break;
            case BoardStatusGlyph.TwoBars:
                FillRoundedRect(left + 2, bottom + 2, 2.8, 8, 1);
                FillRoundedRect(left + 7.2, bottom + 2, 2.8, 8, 1);
                break;
            case BoardStatusGlyph.Exclamation:
                StrokeOval(left, bottom + 0.5, 11, 11, 1.5);
                FillRoundedRect(left + 4.7, bottom + 5.5, 1.6, 4.2, 0.8);
                FillOval(left + 4.6, bottom + 2.9, 1.8, 1.8);
                break;
            case BoardStatusGlyph.Spinner:
                StrokeOval(left + 1, bottom + 1, 10, 10, 1.5);
                FillOval(left + 7.5, bottom + 7.5, 2.4, 2.4);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(glyph), glyph, "unsupported status glyph");
        }
    }

    private void FillRoundedRect(double x, double y, double width, double height, double radius)
    {
        IntPtr path = api.SendPtrRectDoubleDouble(
            api.GetClass("NSBezierPath"),
            Sel("bezierPathWithRoundedRect:xRadius:yRadius:"),
            new MacRect(x, y, width, height),
            radius,
            radius);
        api.SendVoid0(path, Sel("fill"));
    }

    private void FillOval(double x, double y, double width, double height)
    {
        IntPtr path = api.SendPtrRect(
            api.GetClass("NSBezierPath"),
            Sel("bezierPathWithOvalInRect:"),
            new MacRect(x, y, width, height));
        api.SendVoid0(path, Sel("fill"));
    }

    private void StrokeOval(double x, double y, double width, double height, double lineWidth)
    {
        IntPtr path = api.SendPtrRect(
            api.GetClass("NSBezierPath"),
            Sel("bezierPathWithOvalInRect:"),
            new MacRect(x, y, width, height));
        api.SendVoidDouble(path, Sel("setLineWidth:"), lineWidth);
        api.SendVoid0(path, Sel("stroke"));
    }

    private void AddFleetMark(
        IntPtr parent,
        double left,
        double top,
        double size,
        IntPtr color,
        double parentHeight)
    {
        double scale = size / 16.0;
        (double X, double Top, double Width, double Height)[] bars =
        [
            (1, 3, 2.5, 10),
            (5, 1.5, 2.5, 11.5),
            (9, 4, 2.5, 9),
            (13, 2, 2, 11),
        ];
        foreach ((double x, double barTop, double width, double height) in bars)
        {
            double barWidth = width * scale;
            double barHeight = height * scale;
            IntPtr bar = CreateSurface(barWidth, barHeight, color, scale);
            AddLocal(
                parent,
                bar,
                left + (x * scale),
                top + (barTop * scale),
                barWidth,
                barHeight,
                parentHeight,
                owned: true);
        }
    }

    private void AddFolderOutline(IntPtr parent, Palette palette, double parentHeight)
    {
        IntPtr color = palette.TextWeak;
        IntPtr body = CreateSurface(14.6, 11.3, palette.Clear, 1.7, color, 1.25);
        AddLocal(parent, body, 8.7, 9.8, 14.6, 11.3, parentHeight, owned: true);
        IntPtr rim = CreateSurface(14.6, 1.25, color, 0.6);
        AddLocal(parent, rim, 8.7, 13.2, 14.6, 1.25, parentHeight, owned: true);
        IntPtr dash = CreateSurface(6.75, 1.25, color, 0.6);
        AddLocal(parent, dash, 12.6, 17.7, 6.75, 1.25, parentHeight, owned: true);
    }

    private void AddEmptyMark(IntPtr parent, Palette palette, double parentHeight)
    {
        IntPtr color = palette.TextWeak;
        IntPtr first = CreateSurface(3.375, 13.5, palette.Clear, 1.1, color, 1.25);
        AddLocal(parent, first, 8.7, 9.25, 3.375, 13.5, parentHeight, owned: true);
        IntPtr second = CreateSurface(3.375, 9, palette.Clear, 1.1, color, 1.25);
        AddLocal(parent, second, 14.3, 9.25, 3.375, 9, parentHeight, owned: true);
        IntPtr third = CreateSurface(3.375, 11.25, palette.Clear, 1.1, color, 1.25);
        AddLocal(parent, third, 19.9, 9.25, 3.375, 11.25, parentHeight, owned: true);
    }

    private IntPtr CreateSpinner()
    {
        IntPtr spinner = api.SendPtrRect(
            api.SendPtr0(api.GetClass("NSProgressIndicator"), Sel("alloc")),
            Sel("initWithFrame:"),
            new MacRect(0, 0, 16, 16));
        api.SendVoidLong(spinner, Sel("setStyle:"), 1);
        api.SendVoidLong(spinner, Sel("setControlSize:"), 1);
        api.SendVoidBool(spinner, Sel("setDisplayedWhenStopped:"), 0);
        api.SendVoid1(spinner, Sel("startAnimation:"), IntPtr.Zero);
        return spinner;
    }

    private (IntPtr Button, IntPtr Ring) CreateButton(
        string title,
        string actionSelector,
        bool primary,
        bool enabled,
        bool busy,
        Palette palette)
    {
        ButtonColors colors = CreateButtonColors(primary, enabled, busy);
        IntPtr ring = CreateSurface(
            layoutContentWidth + 8,
            ButtonHeight + 8,
            palette.Clear,
            12,
            palette.FocusRing,
            2);
        api.SendVoidBool(ring, Sel("setHidden:"), 1);
        IntPtr button = api.SendPtr3(
            buttonClass,
            Sel("buttonWithTitle:target:action:"),
            Text(string.Empty),
            target,
            Sel(actionSelector));
        api.SendVoidBool(button, Sel("setBordered:"), 0);
        api.SendVoidBool(button, Sel("setWantsLayer:"), 1);
        api.SendVoidLong(button, Sel("setFocusRingType:"), 2);
        api.SendVoidBool(button, Sel("setEnabled:"), enabled ? (byte)1 : (byte)0);
        api.SendVoid1(button, Sel("setAccessibilityLabel:"), Text(title));
        IntPtr layer = api.SendPtr0(button, Sel("layer"));
        api.SendVoidDouble(layer, Sel("setCornerRadius:"), 8);

        var style = new ButtonStyle
        {
            Button = button,
            Ring = ring,
            Action = actionSelector,
            Enabled = enabled,
            Busy = busy,
            Primary = primary,
            Colors = colors,
        };
        double titleWidth = TextWidth(title, 14) + 24;
        bool hasIcon = !busy;
        double groupWidth = (hasIcon ? 16 + InnerGap : 0) + titleWidth;
        double groupLeft = Math.Max(0, (layoutContentWidth - groupWidth) / 2);
        double titleLeft = groupLeft;
        if (hasIcon)
        {
            IntPtr icon = CreateDrawView(16, 16, () => DrawButtonIcon(style));
            style.IconView = icon;
            AddLocal(button, icon, groupLeft, 12, 16, 16, ButtonHeight, owned: true);
            titleLeft += 16 + InnerGap;
        }
        else
        {
            IntPtr spinner = CreateSpinner();
            AddLocal(button, spinner, groupLeft, 12, 16, 16, ButtonHeight, owned: true);
            titleLeft += 16 + InnerGap;
        }

        IntPtr titleLabel = CreateLabel(
            title,
            14,
            bold: true,
            wrapping: false,
            Rgb(colors.Normal.Foreground.R, colors.Normal.Foreground.G, colors.Normal.Foreground.B),
            alignment: 0);
        AddLocal(button, titleLabel, titleLeft, 10, titleWidth, 20, ButtonHeight, owned: false);
        style.Label = titleLabel;
        buttons[button] = style;
        ApplyButtonAppearance(style);
        AddTrackingArea(button);
        return (button, ring);
    }

    private void AddTrackingArea(IntPtr button)
    {
        IntPtr tracking = api.SendPtrRectLongPtrPtr(
            api.SendPtr0(api.GetClass("NSTrackingArea"), Sel("alloc")),
            Sel("initWithRect:options:owner:userInfo:"),
            new MacRect(0, 0, layoutContentWidth, ButtonHeight),
            0x81,
            button,
            IntPtr.Zero);
        api.SendVoid1(button, Sel("addTrackingArea:"), tracking);
        api.SendVoid0(tracking, Sel("release"));
    }

    private ButtonColors CreateButtonColors(bool primary, bool enabled, bool busy)
    {
        ButtonPalette p = layoutDark ? DarkButtonPalette : LightButtonPalette;
        if (busy)
        {
            return ThreeTones(p.Raised, p.BorderControl, p.TextWeak);
        }

        if (!enabled)
        {
            return ThreeTones(p.Inset, p.BorderSubtle, p.TextMuted);
        }

        return primary
            ? CreatePrimaryButtonColors(p)
            : CreateSecondaryButtonColors(p);
    }

    private ButtonColors CreatePrimaryButtonColors(ButtonPalette p) =>
        new(
            CreateTone(p.Accent, p.Accent, p.TextInverse),
            CreateTone(
                p.AccentHover,
                layoutDark ? p.AccentHover : p.BorderStrong,
                p.TextInverse),
            CreateTone(p.AccentSoft, p.Accent, p.TextBase));

    private ButtonColors CreateSecondaryButtonColors(ButtonPalette p) =>
        new(
            CreateTone(p.Raised, p.BorderControl, p.TextBase),
            CreateTone(p.Hover, p.BorderStrong, p.TextBase),
            CreateTone(p.AccentSoft, p.Accent, p.TextBase));

    private ButtonColors ThreeTones(
        (int R, int G, int B) background,
        (int R, int G, int B) border,
        (int R, int G, int B) foreground) =>
        new(
            CreateTone(background, border, foreground),
            CreateTone(background, border, foreground),
            CreateTone(background, border, foreground));

    private ButtonTone CreateTone(
        (int R, int G, int B) background,
        (int R, int G, int B) border,
        (int R, int G, int B) foreground) =>
        new(
            RetainColorCg(background),
            RetainColorCg(border),
            foreground);

    private IntPtr RetainColorCg((int R, int G, int B) color)
    {
        IntPtr nsColor = Rgb(color.R, color.G, color.B);
        return api.RetainCgColor(api.SendPtr0(nsColor, Sel("CGColor")));
    }

    private static ButtonTone CurrentTone(ButtonStyle style)
    {
        if (!style.Enabled || style.Busy)
        {
            return style.Colors.Normal;
        }

        if (style.Pressed)
        {
            return style.Colors.Active;
        }

        return style.Hovered ? style.Colors.Hover : style.Colors.Normal;
    }

    private void ApplyButtonAppearance(ButtonStyle style)
    {
        ButtonTone tone = CurrentTone(style);
        IntPtr layer = api.SendPtr0(style.Button, Sel("layer"));
        api.SendVoid1(layer, Sel("setBackgroundColor:"), tone.BackgroundCg);
        api.SendVoid1(layer, Sel("setBorderColor:"), tone.BorderCg);
        api.SendVoidDouble(layer, Sel("setBorderWidth:"), 1);
        api.SendVoid1(
            style.Label,
            Sel("setTextColor:"),
            Rgb(tone.Foreground.R, tone.Foreground.G, tone.Foreground.B));
        if (style.IconView != IntPtr.Zero)
        {
            api.SendVoidBool(style.IconView, Sel("setNeedsDisplay:"), 1);
        }
    }

    private void DrawButtonIcon(ButtonStyle style)
    {
        ButtonTone tone = CurrentTone(style);
        IntPtr color = Rgb(tone.Foreground.R, tone.Foreground.G, tone.Foreground.B);
        if (style.Primary)
        {
            api.SendVoid0(color, Sel("setFill"));
            FillRoundedRect(1, 2, 3, 12, 1);
            FillRoundedRect(6, 2, 3, 12, 1);
            FillRoundedRect(11, 2, 4, 12, 1);
            return;
        }

        api.SendVoid0(color, Sel("setStroke"));
        IntPtr ring = api.SendPtr0(api.GetClass("NSBezierPath"), Sel("bezierPath"));
        api.SendVoid5Double(
            ring,
            Sel("appendBezierPathWithArcWithCenter:radius:startAngle:endAngle:"),
            8,
            8,
            5.2,
            20,
            320);
        api.SendVoidDouble(ring, Sel("setLineWidth:"), 1.5);
        api.SendVoid0(ring, Sel("stroke"));
        IntPtr arrow = api.SendPtr0(api.GetClass("NSBezierPath"), Sel("bezierPath"));
        api.SendVoidDoubleDouble(arrow, Sel("moveToPoint:"), 13.4, 5.2);
        api.SendVoidDoubleDouble(arrow, Sel("lineToPoint:"), 13.4, 2.8);
        api.SendVoidDoubleDouble(arrow, Sel("lineToPoint:"), 11.0, 2.8);
        api.SendVoidDouble(arrow, Sel("setLineWidth:"), 1.5);
        api.SendVoid0(arrow, Sel("stroke"));
    }

    private IntPtr CreateDrawView(double width, double height, Action draw)
    {
        IntPtr view = api.SendPtrRect(
            api.SendPtr0(drawViewClass, Sel("alloc")),
            Sel("initWithFrame:"),
            new MacRect(0, 0, width, height));
        drawHandlers[view] = draw;
        api.SendVoidBool(view, Sel("setNeedsDisplay:"), 1);
        return view;
    }

    private void HandleDrawRect(IntPtr self, IntPtr command, MacRect dirtyRect)
    {
        if (drawHandlers.TryGetValue(self, out Action? draw))
        {
            draw();
        }
    }

    private IntPtr CreateDashedBorder(
        double width,
        double height,
        double cornerRadius,
        IntPtr color)
    {
        IntPtr path = api.SendPtrRectDoubleDouble(
            api.GetClass("NSBezierPath"),
            Sel("bezierPathWithRoundedRect:xRadius:yRadius:"),
            new MacRect(0.5, 0.5, width - 1, height - 1),
            cornerRadius,
            cornerRadius);
        _ = api.SendPtr0(path, Sel("retain"));
        _ = api.SendPtr0(color, Sel("retain"));
        double[] pattern = [4, 3];
        GCHandle pinned = GCHandle.Alloc(pattern, GCHandleType.Pinned);
        try
        {
            api.SendVoidPtrLongDouble(
                path,
                Sel("setLineDash:count:phase:"),
                pinned.AddrOfPinnedObject(),
                pattern.Length,
                0);
        }
        finally
        {
            pinned.Free();
        }

        api.SendVoidDouble(path, Sel("setLineWidth:"), 1);
        dashedResources.Add((path, color));
        return CreateDrawView(width, height, () =>
        {
            api.SendVoid0(color, Sel("setStroke"));
            api.SendVoid0(path, Sel("stroke"));
        });
    }

    private void AddChipIndicator(
        IntPtr chip,
        double left,
        double top,
        BoardStatusItemState state,
        Palette palette)
    {
        switch (state)
        {
            case BoardStatusItemState.Running:
            case BoardStatusItemState.Empty:
                AddLocal(
                    chip,
                    CreateSurface(8, 8, palette.StatusSuccess, 4),
                    left + 2,
                    top + 2,
                    8,
                    8,
                    24,
                    owned: true);
                break;
            case BoardStatusItemState.Paused:
                AddLocal(
                    chip,
                    CreateSurface(2.8, 8, palette.StatusWarn, 1),
                    left + 2,
                    top + 2,
                    2.8,
                    8,
                    24,
                    owned: true);
                AddLocal(
                    chip,
                    CreateSurface(2.8, 8, palette.StatusWarn, 1),
                    left + 7.2,
                    top + 2,
                    2.8,
                    8,
                    24,
                    owned: true);
                break;
            case BoardStatusItemState.Error:
                IntPtr circle = CreateSurface(12, 12, palette.StatusDanger, 6);
                IntPtr mark = CreateLabel("!", 12, bold: true, wrapping: false, palette.StatusOnFill, alignment: 1);
                AddLocal(circle, mark, 0, -2, 12, 18, 12, owned: false);
                AddLocal(chip, circle, left, top, 12, 12, 24, owned: true);
                break;
            case BoardStatusItemState.Loading:
                AddLocal(
                    chip,
                    CreateSurface(10, 10, palette.Clear, 5, palette.StatusInfo, 2),
                    left + 1,
                    top + 1,
                    10,
                    10,
                    24,
                    owned: true);
                break;
            case BoardStatusItemState.NoFleetOpen:
                AddLocal(
                    chip,
                    CreateSurface(6, 6, palette.StatusNeutral, 1.5),
                    left + 3,
                    top + 3,
                    6,
                    6,
                    24,
                    owned: true);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state), state, "unsupported status state");
        }
    }

    private void ApplyIndicator(BoardStatusItemView view)
    {
        IntPtr image = CreateStatusImage(view.Glyph);
        api.SendVoidBool(image, Sel("setTemplate:"), 1);
        api.SendVoid1(statusButton, Sel("setImage:"), image);
        api.SendVoid0(image, Sel("release"));
        IntPtr label = Text(view.AccessibleLabel);
        api.SendVoid1(statusButton, Sel("setAccessibilityLabel:"), label);
        api.SendVoid1(statusButton, Sel("setToolTip:"), label);
    }

    private void HandleToggle(IntPtr self, IntPtr command, IntPtr sender)
    {
        if (currentView is null)
        {
            return;
        }

        if (popoverShown)
        {
            ClosePopover();
            return;
        }

        ShowPopover(currentView);
    }

    private void ClosePopover() =>
        api.SendVoidSelPtrDouble(
            popover,
            Sel("performSelector:withObject:afterDelay:"),
            Sel("close"),
            IntPtr.Zero,
            0.05);

    private void ClosePopoverNow() => api.SendVoid0(popover, Sel("close"));

    private void ShowPopover(BoardStatusItemView view)
    {
        IntPtr pool = api.AutoreleasePoolPush();
        try
        {
            EnsurePopover();
            RebuildPopoverContent(view);
            api.SendVoidRectPtrLong(
                popover,
                Sel("showRelativeToRect:ofView:preferredEdge:"),
                new MacRect(0, 0, 44, 22),
                statusButton,
                1);
            popoverShown = true;
            ApplyKeyViewLoop();
            FocusAction(OpenBoardAction);
        }
        finally
        {
            api.AutoreleasePoolPop(pool);
        }
    }

    private void EnsurePopover()
    {
        if (popover != IntPtr.Zero)
        {
            return;
        }

        IntPtr popoverClass = api.GetClass("NSPopover");
        popover = api.SendPtr0(api.SendPtr0(popoverClass, Sel("alloc")), Sel("init"));
        api.SendVoidLong(popover, Sel("setBehavior:"), 1);
        api.SendVoidBool(popover, Sel("setAnimates:"), 1);
        api.SendVoid1(popover, Sel("setDelegate:"), target);
    }

    private void RebuildPopoverContent(BoardStatusItemView view)
    {
        string? previousFocus = popoverShown ? CurrentFocusedAction() : null;
        ReleaseIfNeeded(ref popoverController);
        ClearButtonStyles();
        ClearDrawHandlers();
        ClearDashedResources();
        PopoverContent content = BuildContentView(view);
        popoverController = content.Controller;
        contentView = content.View;
        openButton = content.Open;
        refreshButton = content.Refresh;
        api.SendVoid1(popover, Sel("setContentViewController:"), popoverController);
        api.SendVoidSize(popover, Sel("setContentSize:"), new MacSize(layoutPopoverWidth, content.Height));
        if (popoverShown)
        {
            string targetAction = previousFocus == RefreshAction && IsButtonEnabled(refreshButton)
                ? RefreshAction
                : OpenBoardAction;
            FocusAction(targetAction);
        }
    }

    private string? CurrentFocusedAction()
    {
        IntPtr responder = CurrentFirstResponder();
        if (responder == openButton)
        {
            return OpenBoardAction;
        }

        return responder == refreshButton ? RefreshAction : focusedAction;
    }

    private IntPtr CurrentFirstResponder()
    {
        IntPtr window = api.SendPtr0(contentView, Sel("window"));
        return api.SendPtr0(window, Sel("firstResponder"));
    }

    private bool IsButtonEnabled(IntPtr button) =>
        buttons.TryGetValue(button, out ButtonStyle? style) && style.Enabled;

    private void ApplyKeyViewLoop()
    {
        if (contentView != IntPtr.Zero && openButton != IntPtr.Zero)
        {
            ApplyKeyViewLoop(contentView, openButton, refreshButton);
        }
    }

    private void ApplyKeyViewLoop(IntPtr root, IntPtr open, IntPtr refresh)
    {
        api.SendVoid1(root, Sel("setNextKeyView:"), open);
        api.SendVoid1(open, Sel("setNextKeyView:"), refresh == IntPtr.Zero ? open : refresh);
        if (refresh != IntPtr.Zero)
        {
            api.SendVoid1(refresh, Sel("setNextKeyView:"), open);
        }
    }

    private void FocusAction(string action)
    {
        IntPtr targetButton = action == RefreshAction &&
            refreshButton != IntPtr.Zero &&
            IsButtonEnabled(refreshButton)
            ? refreshButton
            : openButton;
        if (targetButton != IntPtr.Zero && contentView != IntPtr.Zero)
        {
            IntPtr window = api.SendPtr0(contentView, Sel("window"));
            api.SendVoid1(window, Sel("makeFirstResponder:"), targetButton);
        }
    }

    private byte HandleBecomeFirstResponder(IntPtr self, IntPtr command)
    {
        if (buttons.TryGetValue(self, out ButtonStyle? style))
        {
            style.Focused = true;
            focusedAction = style.Action;
            foreach ((IntPtr handle, ButtonStyle candidate) in buttons)
            {
                api.SendVoidBool(candidate.Ring, Sel("setHidden:"), handle == self ? (byte)0 : (byte)1);
            }
        }

        return 1;
    }

    private byte HandleResignFirstResponder(IntPtr self, IntPtr command)
    {
        if (buttons.TryGetValue(self, out ButtonStyle? style))
        {
            style.Focused = false;
            if (string.Equals(focusedAction, style.Action, StringComparison.Ordinal))
            {
                focusedAction = null;
            }

            api.SendVoidBool(style.Ring, Sel("setHidden:"), 1);
        }

        return 1;
    }

    private void HandleMouseEntered(IntPtr self, IntPtr command, IntPtr sender)
    {
        if (buttons.TryGetValue(self, out ButtonStyle? style))
        {
            style.Hovered = true;
            ApplyButtonAppearance(style);
        }
    }

    private void HandleMouseExited(IntPtr self, IntPtr command, IntPtr sender)
    {
        if (buttons.TryGetValue(self, out ButtonStyle? style))
        {
            style.Hovered = false;
            ApplyButtonAppearance(style);
        }
    }

    private void SendMouseDownToSuper(IntPtr self, IntPtr superClass, IntPtr sender)
    {
        var super = new MacObjcApi.MacObjcSuper { Receiver = self, SuperClass = superClass };
        api.SendVoid1Super(ref super, Sel("mouseDown:"), sender);
    }

    private void HandleMouseDown(IntPtr self, IntPtr command, IntPtr sender)
    {
        if (!buttons.TryGetValue(self, out ButtonStyle? style))
        {
            SendMouseDownToSuper(self, api.GetClass("NSButton"), sender);
            return;
        }

        IntPtr retained = api.SendPtr0(self, Sel("retain"));
        style.Pressed = true;
        ApplyButtonAppearance(style);
        try
        {
            SendMouseDownToSuper(self, api.GetClass("NSButton"), sender);
        }
        finally
        {
            if (buttons.TryGetValue(self, out ButtonStyle? current) && ReferenceEquals(current, style))
            {
                style.Pressed = false;
                ApplyButtonAppearance(style);
            }

            api.SendVoid0(retained, Sel("release"));
        }
    }

    private void HandleOpenBoard(IntPtr self, IntPtr command, IntPtr sender)
    {
        ClosePopover();
        onAction!(BoardStatusAction.OpenBoard);
    }

    private void HandleRefresh(IntPtr self, IntPtr command, IntPtr sender) =>
        onAction!(BoardStatusAction.Refresh);

    private void HandlePopoverDidClose(IntPtr self, IntPtr command, IntPtr sender)
    {
        popoverShown = false;
        focusedAction = null;
        IntPtr window = api.SendPtr0(statusButton, Sel("window"));
        api.SendVoid1(window, Sel("makeFirstResponder:"), statusButton);
    }

    private bool UseNarrowLayout()
    {
        IntPtr screen = api.SendPtr0(api.GetClass("NSScreen"), Sel("mainScreen"));
        MacRect visibleFrame = api.SendRect0(screen, Sel("visibleFrame"));
        return visibleFrame.Width > 0 && visibleFrame.Width < NarrowScreenThreshold;
    }

    private PopoverContent BuildContentView(BoardStatusItemView view)
    {
        layoutDark = IsDarkAppearance();
        bool narrow = UseNarrowLayout();
        layoutPopoverWidth = narrow ? NarrowPopoverWidth : DefaultPopoverWidth;
        layoutContentWidth = layoutPopoverWidth - (Padding * 2);
        Palette palette = CreatePalette(layoutDark);
        var items = new List<LayoutItem>();
        double top = Padding;
        BuildHeader(view, items, top, palette);
        top += 38 + GroupGap;
        top = BuildStatusLine(view, items, top, palette);
        top = AppendErrorNotice(view, items, top, palette);
        top = BuildStats(view, items, top, palette);
        top = AppendEmptyNotice(view, items, top, palette);
        top = AppendDetail(view, items, top, palette);
        top = AppendButtons(view, items, top, palette);
        return BuildRoot(view, items, top, palette);
    }

    private double AppendErrorNotice(
        BoardStatusItemView view,
        List<LayoutItem> items,
        double top,
        Palette palette)
    {
        if (view.State != BoardStatusItemState.Error ||
            view.NoticeTitle is not { } title ||
            view.NoticeText is not { } text)
        {
            return top;
        }

        return BuildNotice(view.State, title, text, items, top, palette);
    }

    private double AppendEmptyNotice(
        BoardStatusItemView view,
        List<LayoutItem> items,
        double top,
        Palette palette)
    {
        if (view.State == BoardStatusItemState.Error ||
            view.NoticeTitle is not { } title ||
            view.NoticeText is not { } text)
        {
            return top;
        }

        return BuildNotice(view.State, title, text, items, top, palette);
    }

    private double AppendDetail(
        BoardStatusItemView view,
        List<LayoutItem> items,
        double top,
        Palette palette)
    {
        if (view.Detail.Length == 0)
        {
            return top;
        }

        double detailHeight = TextHeight(view.Detail, layoutContentWidth, 18, 12);
        IntPtr detail = CreateLabel(
            view.Detail,
            12,
            bold: false,
            wrapping: true,
            palette.TextWeak);
        items.Add(new LayoutItem(detail, Padding, top, layoutContentWidth, detailHeight, Owned: false));
        return top + detailHeight + GroupGap;
    }

    private double AppendButtons(
        BoardStatusItemView view,
        List<LayoutItem> items,
        double top,
        Palette palette)
    {
        (IntPtr open, IntPtr openRing) = CreateButton(
            "Open Board",
            OpenBoardAction,
            primary: true,
            enabled: true,
            busy: false,
            palette);
        AddButtonItems(items, open, openRing, top, OpenBoardAction);
        top += ButtonHeight;
        if (view.State == BoardStatusItemState.NoFleetOpen)
        {
            return top;
        }

        top += InnerGap;
        (IntPtr refresh, IntPtr refreshRing) = CreateButton(
            view.RefreshLabel,
            RefreshAction,
            primary: false,
            enabled: view.RefreshEnabled,
            busy: view.RefreshBusy,
            palette);
        AddButtonItems(items, refresh, refreshRing, top, RefreshAction);
        return top + ButtonHeight;
    }

    private void AddButtonItems(
        List<LayoutItem> items,
        IntPtr button,
        IntPtr ring,
        double top,
        string action)
    {
        items.Add(new LayoutItem(
            ring,
            Padding - 4,
            top - 4,
            layoutContentWidth + 8,
            ButtonHeight + 8,
            Owned: true));
        items.Add(new LayoutItem(
            button,
            Padding,
            top,
            layoutContentWidth,
            ButtonHeight,
            Owned: false,
            Action: action));
    }

    private PopoverContent BuildRoot(
        BoardStatusItemView view,
        List<LayoutItem> items,
        double contentTop,
        Palette palette)
    {
        double height = contentTop + Padding;
        IntPtr root = CreateSurface(layoutPopoverWidth, height, palette.Panel, 12, palette.BorderSubtle, 1);
        api.SendVoid1(root, Sel("setAccessibilityLabel:"), Text(RootAccessibilityLabel(view)));
        foreach (LayoutItem item in items)
        {
            double bottom = height - item.Top - item.Height;
            api.SendVoidRect(item.View, Sel("setFrame:"), new MacRect(item.Left, bottom, item.Width, item.Height));
            api.SendVoid1(root, Sel("addSubview:"), item.View);
            if (item.Owned)
            {
                api.SendVoid0(item.View, Sel("release"));
            }
        }

        IntPtr open = ButtonByAction(items, "openBoardAction:");
        IntPtr refresh = ButtonByAction(items, "refreshAction:");
        ApplyKeyViewLoop(root, open, refresh);

        IntPtr controller = api.SendPtr2(
            api.SendPtr0(api.GetClass("NSViewController"), Sel("alloc")),
            Sel("initWithNibName:bundle:"),
            IntPtr.Zero,
            IntPtr.Zero);
        api.SendVoid1(controller, Sel("setView:"), root);
        api.SendVoid0(root, Sel("release"));
        return new PopoverContent(controller, root, open, refresh, height);
    }

    private static string RootAccessibilityLabel(BoardStatusItemView view) => view.State switch
    {
        BoardStatusItemState.NoFleetOpen => "Fleet status, no Fleet open",
        BoardStatusItemState.Loading => "Fleet status, loading",
        BoardStatusItemState.Empty => $"Fleet status for {view.WorkspaceName}, empty board",
        BoardStatusItemState.Paused => $"Fleet status for {view.WorkspaceName}, paused",
        BoardStatusItemState.Error when view.Counts is null =>
            $"Fleet status for {view.WorkspaceName}, board read failed, no previous snapshot",
        BoardStatusItemState.Error => $"Fleet status for {view.WorkspaceName}, board read failed",
        _ => $"Fleet status for {view.WorkspaceName}",
    };

    private static IntPtr ButtonByAction(List<LayoutItem> items, string actionSelector) =>
        items.Find(item => item.Action == actionSelector)?.View ?? IntPtr.Zero;

    private void BuildHeader(
        BoardStatusItemView view,
        List<LayoutItem> items,
        double top,
        Palette palette)
    {
        double textLeft = Padding + 32 + GroupGap;
        double textWidth = layoutPopoverWidth - Padding - textLeft;
        if (view.State == BoardStatusItemState.Loading)
        {
            IntPtr mark = CreateSurface(32, 32, palette.Hover, 8);
            items.Add(new LayoutItem(mark, Padding, top + 3, 32, 32, Owned: true));
            IntPtr line1 = CreateSurface(199, 12, palette.Hover, 4);
            items.Add(new LayoutItem(line1, textLeft, top + 7, 199, 12, Owned: true));
            IntPtr line2 = CreateSurface(142, 12, palette.Hover, 4);
            items.Add(new LayoutItem(line2, textLeft, top + 21, 142, 12, Owned: true));
            return;
        }

        IntPtr brand = CreateSurface(32, 32, palette.Raised, 8, palette.BorderSubtle, 1);
        AddFleetMark(brand, 7, 7, 18, palette.TextBase, 32);
        items.Add(new LayoutItem(brand, Padding, top + 3, 32, 32, Owned: true));
        IntPtr name = CreateLabel(view.WorkspaceName, 14, bold: true, wrapping: false, palette.TextBase);
        items.Add(new LayoutItem(name, textLeft, top, textWidth, 20, Owned: false));
        IntPtr path = CreateLabel(
            view.WorkspacePath,
            12,
            bold: false,
            wrapping: false,
            palette.TextMuted,
            monospaced: true);
        items.Add(new LayoutItem(path, textLeft, top + 20, textWidth, 18, Owned: false));
    }

    private double BuildStatusLine(
        BoardStatusItemView view,
        List<LayoutItem> items,
        double top,
        Palette palette)
    {
        (IntPtr background, IntPtr foreground) = StatusColors(view.State, palette);
        double chipWidth = Math.Ceiling(TextWidth(view.StatusLabel, 12)) + 44;
        IntPtr chip = CreateSurface(chipWidth, 24, background, 4);
        AddChipIndicator(chip, InnerGap, 6, view.State, palette);
        IntPtr chipLabel = CreateLabel(
            view.StatusLabel,
            12,
            bold: true,
            wrapping: false,
            foreground);
        AddLocal(chip, chipLabel, InnerGap + 12 + 4, 3, chipWidth - 28, 18, 24, owned: false);
        items.Add(new LayoutItem(chip, Padding, top, chipWidth, 24, Owned: true));

        double updatedWidth = layoutContentWidth - chipWidth - InnerGap;
        IntPtr updated = CreateLabel(
            view.UpdatedLabel,
            12,
            bold: false,
            wrapping: false,
            palette.TextMuted,
            alignment: 2,
            monospaced: true);
        items.Add(new LayoutItem(updated, Padding + chipWidth + InnerGap, top + 3, updatedWidth, 18, Owned: false));
        return top + 24 + GroupGap;
    }

    private double BuildStats(
        BoardStatusItemView view,
        List<LayoutItem> items,
        double top,
        Palette palette)
    {
        const int columns = 2;
        double cardWidth = (layoutContentWidth - InnerGap) / 2;
        if (view.Counts is { } counts &&
            view.State is BoardStatusItemState.Running or BoardStatusItemState.Paused or BoardStatusItemState.Error)
        {
            double labelWidth = cardWidth - 19 - 12;
            double maxLabelHeight = StatLabels
                .Select(label => StatLabelHeight(label, labelWidth))
                .Max();
            double cardHeight = 8 + maxLabelHeight + 4 + 24 + 8;
            AddStat(items, top, 0, columns, cardWidth, cardHeight, "Ready", counts.Ready, palette.StatusNeutral, palette);
            AddStat(items, top, 1, columns, cardWidth, cardHeight, "In progress", counts.InProgress, palette.Accent, palette);
            AddStat(items, top, 2, columns, cardWidth, cardHeight, "Review", counts.Review, palette.StatusInfo, palette);
            AddStat(items, top, 3, columns, cardWidth, cardHeight, "Blocked", counts.Blocked, palette.StatusDanger, palette);
            return top + (2 * cardHeight) + InnerGap + GroupGap;
        }

        if (view.State == BoardStatusItemState.Loading)
        {
            for (int index = 0; index < 4; index++)
            {
                int column = index % columns;
                int row = index / columns;
                IntPtr skeleton = CreateSurface(cardWidth, SkeletonHeight, palette.Raised, 8, palette.BorderSubtle, 1);
                items.Add(new LayoutItem(
                    skeleton,
                    Padding + (column * (cardWidth + InnerGap)),
                    top + (row * (SkeletonHeight + InnerGap)),
                    cardWidth,
                    SkeletonHeight,
                    Owned: true));
            }

            return top + (2 * SkeletonHeight) + InnerGap + GroupGap;
        }

        return top;
    }

    private void AddStat(
        List<LayoutItem> items,
        double top,
        int index,
        int columns,
        double width,
        double cardHeight,
        string label,
        int value,
        IntPtr markColor,
        Palette palette)
    {
        int column = index % columns;
        int row = index / columns;
        double left = Padding + (column * (width + InnerGap));
        double cardTop = top + (row * (cardHeight + InnerGap));
        double labelWidth = width - 19 - 12;
        double labelHeight = StatLabelHeight(label, labelWidth);
        IntPtr card = CreateSurface(width, cardHeight, palette.Raised, 8, palette.BorderSubtle, 1);
        IntPtr mark = CreateSurface(6, 6, markColor, 3);
        AddLocal(card, mark, 12, 12, 6, 6, cardHeight, owned: true);
        IntPtr labelLabel = CreateLabel(label, 12, bold: false, wrapping: true, palette.TextWeak);
        AddLocal(card, labelLabel, 19, 8, labelWidth, labelHeight, cardHeight, owned: false);
        IntPtr valueLabel = CreateLabel(
            value.ToString(CultureInfo.InvariantCulture),
            20,
            bold: true,
            wrapping: false,
            palette.TextBase);
        AddLocal(card, valueLabel, 12, 8 + labelHeight + 4, width - 24, 24, cardHeight, owned: false);
        items.Add(new LayoutItem(card, left, cardTop, width, cardHeight, Owned: true));
    }

    private double BuildNotice(
        BoardStatusItemState state,
        string title,
        string text,
        List<LayoutItem> items,
        double top,
        Palette palette)
    {
        if (state == BoardStatusItemState.Error)
        {
            double textWidth = layoutContentWidth - 24 - 20 - InnerGap;
            double textHeight = TextHeight(text, textWidth, 18, 12);
            double cardHeight = 12 + 20 + 4 + textHeight + 12;
            IntPtr card = CreateSurface(layoutContentWidth, cardHeight, palette.StatusDangerBg, 8, palette.StatusDanger, 1);
            IntPtr icon = CreateSurface(20, 20, palette.StatusDanger, 10);
            IntPtr iconLabel = CreateLabel("!", 12, bold: true, wrapping: false, palette.StatusOnFill, alignment: 1);
            AddLocal(icon, iconLabel, 0, 1, 20, 18, 20, owned: false);
            AddLocal(card, icon, 12, 12, 20, 20, cardHeight, owned: true);
            IntPtr titleLabel = CreateLabel(title, 14, bold: true, wrapping: false, palette.TextBase);
            AddLocal(card, titleLabel, 40, 12, textWidth, 20, cardHeight, owned: false);
            IntPtr textLabel = CreateLabel(text, 12, bold: false, wrapping: true, palette.TextWeak);
            AddLocal(card, textLabel, 40, 36, textWidth, textHeight, cardHeight, owned: false);
            items.Add(new LayoutItem(card, Padding, top, layoutContentWidth, cardHeight, Owned: true));
            return top + cardHeight + GroupGap;
        }

        double noticeTextWidth = layoutContentWidth - 32;
        double noticeTextHeight = TextHeight(text, noticeTextWidth, 18, 12);
        double noticeHeight = 16 + 32 + 8 + 20 + 8 + noticeTextHeight + 16;
        IntPtr emptyCard = CreateSurface(layoutContentWidth, noticeHeight, palette.Panel, 8);
        IntPtr dashed = CreateDashedBorder(layoutContentWidth, noticeHeight, 8, palette.BorderSubtle);
        AddLocal(emptyCard, dashed, 0, 0, layoutContentWidth, noticeHeight, noticeHeight, owned: true);
        IntPtr iconBox = CreateSurface(32, 32, palette.Raised, 8, palette.BorderSubtle, 1);
        if (state == BoardStatusItemState.NoFleetOpen)
        {
            AddFolderOutline(iconBox, palette, 32);
        }
        else
        {
            AddEmptyMark(iconBox, palette, 32);
        }

        AddLocal(emptyCard, iconBox, 16, 16, 32, 32, noticeHeight, owned: true);
        IntPtr emptyTitle = CreateLabel(title, 14, bold: true, wrapping: false, palette.TextBase);
        AddLocal(emptyCard, emptyTitle, 16, 56, noticeTextWidth, 20, noticeHeight, owned: false);
        IntPtr emptyText = CreateLabel(text, 12, bold: false, wrapping: true, palette.TextWeak);
        AddLocal(emptyCard, emptyText, 16, 84, noticeTextWidth, noticeTextHeight, noticeHeight, owned: false);
        items.Add(new LayoutItem(emptyCard, Padding, top, layoutContentWidth, noticeHeight, Owned: true));
        return top + noticeHeight + GroupGap;
    }

    private void AddCallback(string selectorName, ObjcCallback callback) =>
        AddCallback(selectorName, targetClass, callback, "v@:@");

    private void AddCallback(string selectorName, IntPtr cls, Delegate callback, string types)
    {
        rootedCallbacks.Add(callback);
        IntPtr implementation = api.GetFunctionPointer(callback);
        _ = api.AddMethod(cls, Sel(selectorName), implementation, types);
    }

    private void ReleaseIfNeeded(ref IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            api.SendVoid0(handle, Sel("release"));
            handle = IntPtr.Zero;
        }
    }

    private void ClearButtonStyles()
    {
        ButtonTone[] tones = buttons.Values
            .SelectMany(style => new[] { style.Colors.Normal, style.Colors.Hover, style.Colors.Active })
            .ToArray();
        Array.ForEach(tones, ReleaseTone);
        buttons.Clear();
    }

    private void ReleaseTone(ButtonTone tone)
    {
        api.ReleaseCgColor(tone.BackgroundCg);
        api.ReleaseCgColor(tone.BorderCg);
    }

    private void ClearDrawHandlers() => drawHandlers.Clear();

    private void ClearDashedResources()
    {
        foreach ((IntPtr path, IntPtr color) in dashedResources)
        {
            api.SendVoid0(path, Sel("release"));
            api.SendVoid0(color, Sel("release"));
        }

        dashedResources.Clear();
    }

    private void AbortInstall()
    {
        onAction = null;
        currentView = null;
        popoverShown = false;
        focusedAction = null;
        ClearButtonStyles();
        ClearDrawHandlers();
        ClearDashedResources();
        ReleaseIfNeeded(ref target);
        if (targetClass != IntPtr.Zero)
        {
            api.DisposeClass(targetClass);
            targetClass = IntPtr.Zero;
        }

        if (drawViewClass != IntPtr.Zero)
        {
            api.DisposeClass(drawViewClass);
            drawViewClass = IntPtr.Zero;
        }

        if (buttonClass != IntPtr.Zero)
        {
            api.DisposeClass(buttonClass);
            buttonClass = IntPtr.Zero;
        }

        rootedCallbacks.Clear();
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ObjcCallback(IntPtr self, IntPtr command, IntPtr sender);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte ObjcBoolCallback(IntPtr self, IntPtr command);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ObjcRectCallback(IntPtr self, IntPtr command, MacRect dirtyRect);

    private sealed record Palette(
        IntPtr Panel,
        IntPtr Raised,
        IntPtr Hover,
        IntPtr Inset,
        IntPtr BorderSubtle,
        IntPtr FocusRing,
        IntPtr TextBase,
        IntPtr TextWeak,
        IntPtr TextMuted,
        IntPtr Accent,
        IntPtr StatusInfo,
        IntPtr StatusSuccess,
        IntPtr StatusDanger,
        IntPtr StatusWarn,
        IntPtr StatusNeutral,
        IntPtr StatusInfoBg,
        IntPtr StatusSuccessBg,
        IntPtr StatusDangerBg,
        IntPtr StatusWarnBg,
        IntPtr StatusOnFill,
        IntPtr Clear);

    private sealed record LayoutItem(
        IntPtr View,
        double Left,
        double Top,
        double Width,
        double Height,
        bool Owned,
        string? Action = null);

    private sealed record PopoverContent(
        IntPtr Controller,
        IntPtr View,
        IntPtr Open,
        IntPtr Refresh,
        double Height);

    private sealed record ButtonTone(
        IntPtr BackgroundCg,
        IntPtr BorderCg,
        (int R, int G, int B) Foreground);

    private sealed record ButtonColors(ButtonTone Normal, ButtonTone Hover, ButtonTone Active);

    private sealed record ButtonPalette(
        (int R, int G, int B) Raised,
        (int R, int G, int B) Hover,
        (int R, int G, int B) Inset,
        (int R, int G, int B) BorderSubtle,
        (int R, int G, int B) BorderControl,
        (int R, int G, int B) BorderStrong,
        (int R, int G, int B) TextBase,
        (int R, int G, int B) TextWeak,
        (int R, int G, int B) TextMuted,
        (int R, int G, int B) TextInverse,
        (int R, int G, int B) Accent,
        (int R, int G, int B) AccentHover,
        (int R, int G, int B) AccentSoft);

    private static readonly ButtonPalette DarkButtonPalette = new(
        (25, 32, 42),
        (33, 41, 53),
        (4, 7, 14),
        (53, 62, 74),
        (112, 130, 152),
        (150, 163, 178),
        (234, 239, 245),
        (181, 191, 203),
        (148, 160, 174),
        (252, 252, 252),
        (0, 97, 216),
        (0, 82, 189),
        (38, 50, 78));

    private static readonly ButtonPalette LightButtonPalette = new(
        (255, 255, 255),
        (234, 239, 245),
        (234, 239, 245),
        (208, 216, 225),
        (111, 124, 140),
        (72, 86, 106),
        (18, 27, 40),
        (66, 78, 94),
        (88, 100, 116),
        (255, 255, 255),
        (0, 91, 210),
        (0, 91, 210),
        (227, 235, 255));

    private sealed class ButtonStyle
    {
        public IntPtr Button { get; init; }

        public IntPtr Ring { get; init; }

        public IntPtr Label { get; set; }

        public IntPtr IconView { get; set; }

        public string Action { get; init; } = string.Empty;

        public bool Enabled { get; init; }

        public bool Busy { get; init; }

        public bool Primary { get; init; }

        public ButtonColors Colors { get; init; } = null!;

        public bool Hovered { get; set; }

        public bool Pressed { get; set; }

        public bool Focused { get; set; }
    }
}
