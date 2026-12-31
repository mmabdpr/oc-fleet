using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.InteropServices;
using BoardPrototype.Desktop;

namespace BoardPrototype.Tests;

internal sealed class FakeStatusPlatform(bool isMacOS) : IMacStatusPlatform
{
    public bool IsMacOS => isMacOS;
}

internal sealed class FakeObjc
{
    private static readonly FrozenSet<string> NamedColorSelectors = new[]
    {
        "labelColor",
        "secondaryLabelColor",
        "controlAccentColor",
        "whiteColor",
        "clearColor",
    }.ToFrozenSet(StringComparer.Ordinal);

    private int nextId = 0x1000;
    private readonly Dictionary<IntPtr, string> selectors = new();
    private readonly Dictionary<string, IntPtr> selectorIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IntPtr> classIds = new(StringComparer.Ordinal);
    private readonly Dictionary<IntPtr, string> classNames = new();
    private readonly Dictionary<IntPtr, IntPtr> instanceClasses = new();
    private readonly Dictionary<IntPtr, string> strings = new();
    private readonly Dictionary<IntPtr, Delegate> functionPointers = new();
    private readonly Dictionary<(IntPtr Class, IntPtr Selector), Delegate> methods = new();
    private readonly Dictionary<IntPtr, IntPtr> cgColorSources = new();

    public FakeObjc()
    {
        Api = new MacObjcApi
        {
            GetClass = GetClass,
            Selector = Selector,
            AllocateClass = AllocateClass,
            AddMethod = AddMethod,
            RegisterClass = RegisterClass,
            DisposeClass = DisposeClass,
            CreateInstance = CreateInstance,
            GetFunctionPointer = GetFunctionPointer,
            AutoreleasePoolPush = PushPool,
            AutoreleasePoolPop = PopPool,
            RetainCgColor = RetainCgColor,
            ReleaseCgColor = ReleaseCgColor,
            SendPtr0 = SendPtr0,
            SendPtr1 = SendPtr1,
            SendPtr2 = SendPtr2,
            SendPtr3 = SendPtr3,
            SendPtrDouble = SendPtrDouble,
            SendPtrDoubleDouble = SendPtrDoubleDouble,
            SendPtr4Double = SendPtr4Double,
            SendPtrCString = SendPtrCString,
            SendPtrRect = SendPtrRect,
            SendPtrRectDoubleDouble = SendPtrRectDoubleDouble,
            SendPtrSize = SendPtrSize,
            SendBoolPtr = SendBoolPtr,
            SendBool0 = SendBool0,
            SendVoid0 = SendVoid0,
            SendVoid1 = SendVoid1,
            SendVoidLong = SendVoidLong,
            SendVoidBool = SendVoidBool,
            SendVoidDouble = SendVoidDouble,
            SendVoidSize = SendVoidSize,
            SendVoidRect = SendVoidRect,
            SendVoidRectPtrLong = SendVoidRectPtrLong,
            SendVoidSelPtrDouble = SendVoidSelPtrDouble,
            SendPtrRectLongPtrPtr = SendPtrRectLongPtrPtr,
            SendRect0 = SendRect0,
            SendVoid1Super = SendVoid1Super,
            SendVoidPtrLongDouble = SendVoidPtrLongDouble,
            SendVoidDoubleDouble = SendVoidDoubleDouble,
            SendVoid5Double = SendVoid5Double,
        };
    }

    public MacObjcApi Api { get; }

    public string AppearanceName { get; init; } = "NSAppearanceNameAqua";

    public MacRect ScreenFrame { get; init; } = new(0, 0, 1440, 900);

    public bool FailAllocateClass { get; init; }

    public bool FailDrawViewClass { get; init; }

    public bool FailTargetClass { get; init; }

    public bool FailCreateInstance { get; init; }

    public bool FailStatusItem { get; init; }

    public IntPtr ButtonClass { get; private set; }

    public IntPtr TargetClass { get; private set; }

    public IntPtr TargetInstance { get; private set; }

    public IntPtr StatusItem { get; private set; }

    public IntPtr StatusButton { get; private set; }

    public List<string> Calls { get; } = [];

    public List<double> StatusItemLengths { get; } = [];

    public List<IntPtr> RegisteredClasses { get; } = [];

    public List<IntPtr> DisposedClasses { get; } = [];

    public List<IntPtr> Released { get; } = [];

    public List<IntPtr> Retained { get; } = [];

    public List<IntPtr> RetainedCgColors { get; } = [];

    public List<IntPtr> ReleasedCgColors { get; } = [];

    public HashSet<IntPtr> OwnedAllocations { get; } = [];

    public List<IntPtr> OwnedLayerViews { get; } = [];

    public List<IntPtr> Popovers { get; } = [];

    public List<IntPtr> Controllers { get; } = [];

    public List<IntPtr> Labels { get; } = [];

    public List<IntPtr> Buttons { get; } = [];

    public List<IntPtr> DrawViews { get; } = [];

    public List<IntPtr> TrackingAreas { get; } = [];

    public List<(IntPtr Path, double[] Pattern, double Phase)> LineDashCalls { get; } = [];

    public List<(IntPtr Button, string Selector, IntPtr Background, IntPtr Border)> SuperPresses { get; } = [];

    public Action? SuperMouseDown { get; set; }

    public List<string> LabelTexts { get; } = [];

    public Dictionary<IntPtr, string> LabelTextByView { get; } = [];

    public Dictionary<IntPtr, List<IntPtr>> Subviews { get; } = [];

    public Dictionary<IntPtr, string> AccessibilityLabels { get; } = [];

    public Dictionary<IntPtr, string> Tooltips { get; } = [];

    public Dictionary<(IntPtr Receiver, string Selector), IntPtr> ObjectValues { get; } = [];

    public Dictionary<(IntPtr Receiver, string Selector), nint> LongValues { get; } = [];

    public Dictionary<(IntPtr Receiver, string Selector), bool> BoolValues { get; } = [];

    public Dictionary<(IntPtr Receiver, string Selector), double> DoubleValues { get; } = [];

    public Dictionary<IntPtr, IntPtr> NextKeyViews { get; } = [];

    public Dictionary<IntPtr, IntPtr> ButtonTargets { get; } = [];

    public Dictionary<IntPtr, string> ButtonActions { get; } = [];

    public Dictionary<IntPtr, MacRect> Frames { get; } = [];

    public Dictionary<IntPtr, MacSize> ImageSizes { get; } = [];

    public HashSet<IntPtr> FocusLockedImages { get; } = [];

    public HashSet<IntPtr> FocusUnlockedImages { get; } = [];

    public Dictionary<IntPtr, (MacRect Rect, double RadiusX, double RadiusY)> RoundedPaths { get; } = [];

    public Dictionary<IntPtr, MacRect> OvalPaths { get; } = [];

    public List<IntPtr> FilledPaths { get; } = [];

    public List<IntPtr> StrokedPaths { get; } = [];

    public Dictionary<IntPtr, double> LineWidths { get; } = [];

    public Dictionary<IntPtr, List<double>> BorderWidths { get; } = [];

    public Dictionary<IntPtr, (double R, double G, double B, double A)> SrgbColors { get; } = [];

    public Dictionary<IntPtr, (string Selector, double Size, double Weight)> Fonts { get; } = [];

    public List<IntPtr> StartedSpinners { get; } = [];

    public List<(IntPtr Popover, MacRect Rect, IntPtr View, nint Edge)> ShowCalls { get; } = [];

    public List<IntPtr> FirstResponders { get; } = [];

    public List<IntPtr> ClosedPopovers { get; } = [];

    public List<IntPtr> RemovedStatusItems { get; } = [];

    public (double Width, double Height)? ContentSize { get; private set; }

    public IntPtr ObjectValue(IntPtr receiver, string selector) =>
        ObjectValues[(receiver, selector)];

    public nint LongValue(IntPtr receiver, string selector) =>
        LongValues[(receiver, selector)];

    public double DoubleValue(IntPtr receiver, string selector) =>
        DoubleValues[(receiver, selector)];

    public string SelectorName(IntPtr selector) => selectors[selector];

    public IntPtr ButtonByAction(string action) =>
        Buttons.Find(button => ButtonActions.GetValueOrDefault(button) == action);

    public IntPtr ButtonByTitle(string title) =>
        Buttons.Find(button => ButtonTitle(button) == title);

    public string? ButtonTitle(IntPtr button)
    {
        if (!Subviews.TryGetValue(button, out List<IntPtr>? children))
        {
            return null;
        }

        foreach (IntPtr child in children)
        {
            if (LabelTextByView.TryGetValue(child, out string? text) && text.Length > 0)
            {
                return text;
            }
        }

        return null;
    }

    public IntPtr LabelColor(IntPtr container)
    {
        if (Subviews.TryGetValue(container, out List<IntPtr>? children))
        {
            foreach (IntPtr child in children)
            {
                if (LabelTextByView.ContainsKey(child) &&
                    ObjectValues.TryGetValue((child, "setTextColor:"), out IntPtr color))
                {
                    return color;
                }
            }
        }

        throw new InvalidOperationException("no label color");
    }

    public (int R, int G, int B) Rgb255(IntPtr receiver, string selector) =>
        Color255(ObjectValues[(receiver, selector)]);

    public (int R, int G, int B) Color255(IntPtr color)
    {
        IntPtr source = cgColorSources.TryGetValue(color, out IntPtr origin) ? origin : color;
        (double r, double g, double b, _) = SrgbColors[source];
        return (
            (int)Math.Round(r * 255, MidpointRounding.AwayFromZero),
            (int)Math.Round(g * 255, MidpointRounding.AwayFromZero),
            (int)Math.Round(b * 255, MidpointRounding.AwayFromZero));
    }

    public void InvokeCallback(IntPtr instance, string selector)
    {
        IntPtr classId = instanceClasses[instance];
        IntPtr selectorId = Selector(selector);
        methods[(classId, selectorId)].DynamicInvoke(instance, selectorId, IntPtr.Zero);
    }

    public void InvokeBoolCallback(IntPtr instance, string selector)
    {
        IntPtr classId = instanceClasses[instance];
        IntPtr selectorId = Selector(selector);
        _ = methods[(classId, selectorId)].DynamicInvoke(instance, selectorId);
    }

    public void InvokeRectCallback(IntPtr instance, string selector, MacRect rect)
    {
        IntPtr classId = instanceClasses[instance];
        IntPtr selectorId = Selector(selector);
        methods[(classId, selectorId)].DynamicInvoke(instance, selectorId, rect);
    }

    public void InvokeMouseDown(IntPtr instance)
    {
        IntPtr classId = instanceClasses[instance];
        IntPtr selectorId = Selector("mouseDown:");
        methods[(classId, selectorId)].DynamicInvoke(instance, selectorId, IntPtr.Zero);
    }

    public void InvokeMouseEntered(IntPtr instance) => InvokeCallback(instance, "mouseEntered:");

    public void InvokeMouseExited(IntPtr instance) => InvokeCallback(instance, "mouseExited:");

    public void Focus(IntPtr instance) =>
        SendVoid1(IntPtr.Zero, Selector("makeFirstResponder:"), instance);

    public IntPtr SelectorId(string name) => Selector(name);

    public Dictionary<(IntPtr Class, IntPtr Selector), Delegate> Methods => methods;

    private IntPtr NewId()
    {
        nextId += 0x10;
        return new IntPtr(nextId);
    }

    private IntPtr GetClass(string name)
    {
        if (classIds.TryGetValue(name, out IntPtr existing))
        {
            return existing;
        }

        IntPtr id = NewId();
        classIds[name] = id;
        classNames[id] = name;
        return id;
    }

    private IntPtr Selector(string name)
    {
        if (selectorIds.TryGetValue(name, out IntPtr existing))
        {
            return existing;
        }

        IntPtr id = NewId();
        selectorIds[name] = id;
        selectors[id] = name;
        return id;
    }

    private IntPtr AllocateClass(IntPtr superclass, string name)
    {
        Calls.Add("allocateClass:" + name);
        bool button = name.StartsWith("FleetPopoverButton_", StringComparison.Ordinal);
        bool drawView = name.StartsWith("FleetDrawView_", StringComparison.Ordinal);
        bool target = name.StartsWith("FleetBoardStatusTarget_", StringComparison.Ordinal);
        if (FailAllocateClass || (FailDrawViewClass && drawView) || (FailTargetClass && target))
        {
            return IntPtr.Zero;
        }

        IntPtr id = NewId();
        classIds[name] = id;
        classNames[id] = name;
        if (button)
        {
            ButtonClass = id;
        }
        else if (target)
        {
            TargetClass = id;
        }

        return id;
    }

    private byte AddMethod(IntPtr cls, IntPtr selector, IntPtr implementation, string types)
    {
        Calls.Add($"addMethod:{SelectorName(selector)}:{types}");
        methods[(cls, selector)] = functionPointers[implementation];
        return 1;
    }

    private void RegisterClass(IntPtr cls)
    {
        RegisteredClasses.Add(cls);
        Calls.Add("registerClass:" + classNames[cls]);
    }

    private void DisposeClass(IntPtr cls)
    {
        DisposedClasses.Add(cls);
        Calls.Add("disposeClass:" + classNames[cls]);
    }

    private IntPtr CreateInstance(IntPtr cls, nuint extraBytes)
    {
        Calls.Add($"createInstance:{classNames[cls]}:{extraBytes}");
        if (FailCreateInstance)
        {
            return IntPtr.Zero;
        }

        IntPtr id = NewId();
        instanceClasses[id] = cls;
        TargetInstance = id;
        return id;
    }

    private IntPtr GetFunctionPointer(Delegate callback)
    {
        IntPtr pointer = NewId();
        functionPointers[pointer] = callback;
        return pointer;
    }

    private IntPtr PushPool()
    {
        IntPtr token = NewId();
        Calls.Add("poolPush");
        return token;
    }

    private void PopPool(IntPtr token) =>
        Calls.Add("poolPop:" + token.ToString(CultureInfo.InvariantCulture));

    private IntPtr SendPtr0(IntPtr receiver, IntPtr selector)
    {
        string sel = SelectorName(selector);
        string? receiverClass = classNames.GetValueOrDefault(receiver);
        Calls.Add($"{NameOf(receiver)}.{sel}");
        if (sel == "retain")
        {
            Retained.Add(receiver);
        }

        if (TrySendPtr0Named(receiver, sel, out IntPtr named))
        {
            return named;
        }

        if (sel == "effectiveAppearance")
        {
            return GetOrCreate(receiver, "effectiveAppearance", "NSAppearance");
        }

        if (sel == "name")
        {
            return StringObject(AppearanceName);
        }

        if (sel == "alloc")
        {
            return AllocateObject(receiverClass ?? "NSObject");
        }

        if (sel == "init")
        {
            return receiver;
        }

        return NamedColorSelectors.Contains(sel)
            ? NamedColor(sel)
            : SendPtr0Property(receiver, sel);
    }

    private bool TrySendPtr0Named(IntPtr receiver, string sel, out IntPtr result)
    {
        result = sel switch
        {
            "systemStatusBar" => GetClass("NSStatusBar"),
            "sharedApplication" => GetOrCreateSingleton("NSApplication", "sharedApplication"),
            "mainScreen" => GetOrCreateSingleton("NSScreen", "mainScreen"),
            "retain" => receiver,
            "bezierPath" => NewNamedObject("BezierPath"),
            _ => IntPtr.Zero,
        };
        return result != IntPtr.Zero;
    }

    private IntPtr SendPtr0Property(IntPtr receiver, string selector) => selector switch
    {
        "button" => RememberStatusButton(),
        "layer" => GetOrCreate(receiver, "layer", "Layer"),
        "window" => GetOrCreate(receiver, "window", "Window"),
        "firstResponder" => FirstResponders.Count == 0 ? IntPtr.Zero : FirstResponders[^1],
        "CGColor" => NewCgColor(receiver),
        "view" => ObjectValues.GetValueOrDefault((receiver, "setView:")),
        "cell" => GetOrCreate(receiver, "cell", "Cell"),
        "image" => ObjectValues.GetValueOrDefault((receiver, "setImage:")),
        _ => NewNamedObject(selector),
    };

    private IntPtr RememberStatusButton()
    {
        StatusButton = NewNamedObject("StatusButton");
        return StatusButton;
    }

    private IntPtr SendPtr1(IntPtr receiver, IntPtr selector, IntPtr arg)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{NameOf(arg)}");
        if (sel is "labelWithString:" or "wrappingLabelWithString:")
        {
            IntPtr label = NewNamedObject("Label");
            Labels.Add(label);
            string text = StringValue(arg);
            LabelTexts.Add(text);
            LabelTextByView[label] = text;
            ObjectValues[(label, sel)] = arg;
            return label;
        }

        if (sel == "init")
        {
            return receiver;
        }

        return NewNamedObject(sel);
    }

    private IntPtr SendPtr2(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{NameOf(arg1)}:{NameOf(arg2)}");
        if (sel == "initWithNibName:bundle:")
        {
            IntPtr controller = receiver;
            Controllers.Add(controller);
            return controller;
        }

        return NewNamedObject(sel);
    }

    private IntPtr SendPtr3(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2, IntPtr arg3)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{NameOf(arg1)}:{NameOf(arg2)}:{NameOf(arg3)}");
        if (sel == "buttonWithTitle:target:action:")
        {
            IntPtr button = NewNamedObject("Button");
            instanceClasses[button] = receiver;
            Buttons.Add(button);
            ObjectValues[(button, "__title")] = arg1;
            ButtonTargets[button] = arg2;
            ButtonActions[button] = SelectorName(arg3);
            return button;
        }

        return NewNamedObject(sel);
    }

    private IntPtr SendPtrDouble(IntPtr receiver, IntPtr selector, double arg)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{arg.ToString(CultureInfo.InvariantCulture)}");
        if (sel == "statusItemWithLength:")
        {
            StatusItemLengths.Add(arg);
            if (FailStatusItem)
            {
                return IntPtr.Zero;
            }

            StatusItem = NewNamedObject("StatusItem");
            return StatusItem;
        }

        if (sel is "systemFontOfSize:" or "boldSystemFontOfSize:")
        {
            IntPtr font = NewNamedObject("Font");
            Fonts[font] = (sel, arg, 0);
            return font;
        }

        if (sel == "colorWithAlphaComponent:")
        {
            return NewNamedObject("Color");
        }

        return NewNamedObject(sel);
    }

    private IntPtr SendPtrDoubleDouble(IntPtr receiver, IntPtr selector, double arg1, double arg2)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{arg1.ToString(CultureInfo.InvariantCulture)}:{arg2.ToString(CultureInfo.InvariantCulture)}");
        if (sel is "systemFontOfSize:weight:" or "monospacedSystemFontOfSize:weight:")
        {
            IntPtr font = NewNamedObject("Font");
            Fonts[font] = (sel, arg1, arg2);
            return font;
        }

        return NewNamedObject(sel);
    }

    private IntPtr SendPtr4Double(
        IntPtr receiver,
        IntPtr selector,
        double arg1,
        double arg2,
        double arg3,
        double arg4)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}");
        if (sel == "colorWithSRGBRed:green:blue:alpha:")
        {
            IntPtr color = NewNamedObject("Color");
            SrgbColors[color] = (arg1, arg2, arg3, arg4);
            return color;
        }

        return NewNamedObject(sel);
    }

    private IntPtr SendPtrCString(IntPtr receiver, IntPtr selector, string value)
    {
        Calls.Add($"{NameOf(receiver)}.{SelectorName(selector)}:{value}");
        return StringObject(value);
    }

    private IntPtr SendPtrRect(IntPtr receiver, IntPtr selector, MacRect rect)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}");
        if (sel == "initWithFrame:")
        {
            Frames[receiver] = rect;
            if (instanceClasses.TryGetValue(receiver, out IntPtr cls) &&
                classNames.TryGetValue(cls, out string? name) &&
                name.StartsWith("FleetDrawView_", StringComparison.Ordinal))
            {
                DrawViews.Add(receiver);
            }

            return receiver;
        }

        if (sel == "bezierPathWithOvalInRect:")
        {
            IntPtr path = NewNamedObject("BezierPath");
            OvalPaths[path] = rect;
            return path;
        }

        return NewNamedObject(sel);
    }

    private IntPtr SendPtrRectDoubleDouble(
        IntPtr receiver,
        IntPtr selector,
        MacRect rect,
        double arg1,
        double arg2)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}");
        if (sel == "bezierPathWithRoundedRect:xRadius:yRadius:")
        {
            IntPtr path = NewNamedObject("BezierPath");
            RoundedPaths[path] = (rect, arg1, arg2);
            return path;
        }

        return NewNamedObject(sel);
    }

    private IntPtr SendPtrSize(IntPtr receiver, IntPtr selector, MacSize size)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}");
        if (sel == "initWithSize:")
        {
            ImageSizes[receiver] = size;
            return receiver;
        }

        return NewNamedObject(sel);
    }

    private byte SendBoolPtr(IntPtr receiver, IntPtr selector, IntPtr arg)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{NameOf(arg)}");
        if (sel == "isEqualToString:")
        {
            return StringValue(receiver) == StringValue(arg) ? (byte)1 : (byte)0;
        }

        return 0;
    }

    private byte SendBool0(IntPtr receiver, IntPtr selector)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}");
        return 0;
    }

    private void SendVoid0(IntPtr receiver, IntPtr selector)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}");
        switch (sel)
        {
            case "release":
                Released.Add(receiver);
                break;
            case "lockFocus":
                FocusLockedImages.Add(receiver);
                break;
            case "unlockFocus":
                FocusUnlockedImages.Add(receiver);
                break;
            case "fill":
                FilledPaths.Add(receiver);
                break;
            case "stroke":
                StrokedPaths.Add(receiver);
                break;
            case "close":
                ClosedPopovers.Add(receiver);
                break;
            default:
                break;
        }
    }

    private void SendVoid1(IntPtr receiver, IntPtr selector, IntPtr arg)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{NameOf(arg)}");
        ObjectValues[(receiver, sel)] = arg;
        _ = RecordCommonPointerValue(receiver, sel, arg) || RecordVoid1Special(receiver, sel, arg);
    }

    private bool RecordVoid1Special(IntPtr receiver, string sel, IntPtr arg)
    {
        switch (sel)
        {
            case "addSubview:":
                RecordAddSubview(receiver, arg);
                return true;
            case "addTrackingArea:":
                TrackingAreas.Add(arg);
                return true;
            case "makeFirstResponder:":
                FirstResponders.Add(arg);
                if (instanceClasses.TryGetValue(arg, out IntPtr responderClass) &&
                    methods.TryGetValue((responderClass, Selector("becomeFirstResponder")), out Delegate? become))
                {
                    _ = become.DynamicInvoke(arg, Selector("becomeFirstResponder"));
                }

                return true;
            case "performClose:":
                ClosedPopovers.Add(receiver);
                return true;
            case "removeStatusItem:":
                RemovedStatusItems.Add(arg);
                return true;
            case "startAnimation:":
                StartedSpinners.Add(receiver);
                return true;
            default:
                return false;
        }
    }

    private bool RecordCommonPointerValue(IntPtr receiver, string selector, IntPtr value)
    {
        switch (selector)
        {
            case "setAccessibilityLabel:":
                AccessibilityLabels[receiver] = StringValue(value);
                return true;
            case "setToolTip:":
                Tooltips[receiver] = StringValue(value);
                return true;
            case "setNextKeyView:":
                NextKeyViews[receiver] = value;
                return true;
            case "setTarget:":
                ButtonTargets[receiver] = value;
                return true;
            case "setAction:":
                ButtonActions[receiver] = SelectorName(value);
                return true;
            default:
                return false;
        }
    }

    private void RecordAddSubview(IntPtr receiver, IntPtr child)
    {
        if (!Subviews.TryGetValue(receiver, out List<IntPtr>? children))
        {
            children = [];
            Subviews[receiver] = children;
        }

        children.Add(child);
    }

    private void SendVoidLong(IntPtr receiver, IntPtr selector, nint arg)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{arg.ToString(CultureInfo.InvariantCulture)}");
        LongValues[(receiver, sel)] = arg;
    }

    private void SendVoidBool(IntPtr receiver, IntPtr selector, byte arg)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{arg.ToString(CultureInfo.InvariantCulture)}");
        BoolValues[(receiver, sel)] = arg != 0;
        if (sel == "setWantsLayer:" && arg != 0 && OwnedAllocations.Contains(receiver) &&
            !OwnedLayerViews.Contains(receiver))
        {
            OwnedLayerViews.Add(receiver);
        }
    }

    private void SendVoidDouble(IntPtr receiver, IntPtr selector, double arg)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{arg.ToString(CultureInfo.InvariantCulture)}");
        DoubleValues[(receiver, sel)] = arg;
        if (sel == "setLineWidth:")
        {
            LineWidths[receiver] = arg;
        }
        else if (sel == "setBorderWidth:")
        {
            if (!BorderWidths.TryGetValue(receiver, out List<double>? widths))
            {
                widths = [];
                BorderWidths[receiver] = widths;
            }

            widths.Add(arg);
        }
    }

    private void SendVoidSize(IntPtr receiver, IntPtr selector, MacSize size)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{size.Width.ToString(CultureInfo.InvariantCulture)}x{size.Height.ToString(CultureInfo.InvariantCulture)}");
        if (sel == "setContentSize:")
        {
            ContentSize = (size.Width, size.Height);
        }
    }

    private void SendVoidRect(IntPtr receiver, IntPtr selector, MacRect rect)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}");
        if (sel == "setFrame:")
        {
            Frames[receiver] = rect;
        }
    }

    private void SendVoidRectPtrLong(IntPtr receiver, IntPtr selector, MacRect rect, IntPtr view, nint edge)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{NameOf(view)}:{edge.ToString(CultureInfo.InvariantCulture)}");
        ShowCalls.Add((receiver, rect, view, edge));
    }

    private void SendVoidSelPtrDouble(
        IntPtr receiver,
        IntPtr selector,
        IntPtr argumentSelector,
        IntPtr argument,
        double delay)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{SelectorName(argumentSelector)}");
        if (sel == "performSelector:withObject:afterDelay:" &&
            SelectorName(argumentSelector) == "close")
        {
            ClosedPopovers.Add(receiver);
        }
    }

    private IntPtr SendPtrRectLongPtrPtr(
        IntPtr receiver,
        IntPtr selector,
        MacRect rect,
        nint options,
        IntPtr owner,
        IntPtr userInfo)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{options.ToString(CultureInfo.InvariantCulture)}");
        if (sel == "initWithRect:options:owner:userInfo:")
        {
            Frames[receiver] = rect;
            return receiver;
        }

        return NewNamedObject(sel);
    }

    private MacRect SendRect0(IntPtr receiver, IntPtr selector)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}");
        return sel == "visibleFrame" ? ScreenFrame : default;
    }

    private void SendVoid1Super(ref MacObjcApi.MacObjcSuper super, IntPtr selector, IntPtr arg)
    {
        string sel = SelectorName(selector);
        IntPtr receiver = super.Receiver;
        Calls.Add($"{NameOf(receiver)}.super.{sel}:{NameOf(arg)}");
        IntPtr layer = ObjectValues.TryGetValue((receiver, "layer"), out IntPtr existingLayer)
            ? existingLayer
            : IntPtr.Zero;
        IntPtr background = layer == IntPtr.Zero
            ? IntPtr.Zero
            : ObjectValues.GetValueOrDefault((layer, "setBackgroundColor:"));
        IntPtr border = layer == IntPtr.Zero
            ? IntPtr.Zero
            : ObjectValues.GetValueOrDefault((layer, "setBorderColor:"));
        SuperPresses.Add((receiver, sel, background, border));
        if (sel == "mouseDown:")
        {
            SuperMouseDown?.Invoke();
        }
    }

    private void SendVoidPtrLongDouble(
        IntPtr receiver,
        IntPtr selector,
        IntPtr pattern,
        nint count,
        double phase)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{count.ToString(CultureInfo.InvariantCulture)}");
        double[] values = new double[(int)count];
        if (pattern != IntPtr.Zero && count > 0)
        {
            Marshal.Copy(pattern, values, 0, (int)count);
        }

        LineDashCalls.Add((receiver, values, phase));
    }

    private void SendVoidDoubleDouble(
        IntPtr receiver,
        IntPtr selector,
        double arg1,
        double arg2)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{arg1.ToString(CultureInfo.InvariantCulture)}:{arg2.ToString(CultureInfo.InvariantCulture)}");
    }

    private void SendVoid5Double(
        IntPtr receiver,
        IntPtr selector,
        double arg1,
        double arg2,
        double arg3,
        double arg4,
        double arg5)
    {
        string sel = SelectorName(selector);
        Calls.Add($"{NameOf(receiver)}.{sel}:{arg1.ToString(CultureInfo.InvariantCulture)}");
    }

    private IntPtr AllocateObject(string className)
    {
        IntPtr id = NewNamedObject(className);
        instanceClasses[id] = GetClass(className);
        OwnedAllocations.Add(id);
        if (className == "NSPopover")
        {
            Popovers.Add(id);
        }

        return id;
    }

    private IntPtr NewNamedObject(string name)
    {
        IntPtr id = NewId();
        instanceClasses[id] = GetClass(name);
        return id;
    }

    private IntPtr GetOrCreate(IntPtr owner, string selector, string kind)
    {
        if (ObjectValues.TryGetValue((owner, selector), out IntPtr existing))
        {
            return existing;
        }

        IntPtr id = NewNamedObject(kind);
        ObjectValues[(owner, selector)] = id;
        return id;
    }

    private IntPtr GetOrCreateSingleton(string kind, string selector)
    {
        if (classIds.TryGetValue("singleton:" + selector, out IntPtr existing))
        {
            return existing;
        }

        IntPtr id = NewNamedObject(kind);
        classIds["singleton:" + selector] = id;
        return id;
    }

    private IntPtr StringObject(string value)
    {
        IntPtr id = NewNamedObject("NSString");
        strings[id] = value;
        return id;
    }

    private IntPtr RetainCgColor(IntPtr color)
    {
        RetainedCgColors.Add(color);
        return color;
    }

    private void ReleaseCgColor(IntPtr color) => ReleasedCgColors.Add(color);

    private IntPtr NewCgColor(IntPtr source)
    {
        IntPtr id = NewNamedObject("CGColor");
        cgColorSources[id] = source;
        return id;
    }

    private IntPtr NamedColor(string name)
    {
        string key = "Color:" + name;
        if (classIds.TryGetValue(key, out IntPtr existing))
        {
            return existing;
        }

        IntPtr id = NewNamedObject("Color");
        classIds[key] = id;
        return id;
    }

    private string StringValue(IntPtr id) =>
        strings.TryGetValue(id, out string? value) ? value : $"#{id:X}";

    private string NameOf(IntPtr id)
    {
        if (strings.TryGetValue(id, out string? value))
        {
            return "\"" + value + "\"";
        }

        if (selectors.TryGetValue(id, out string? selector))
        {
            return "@" + selector;
        }

        if (classNames.TryGetValue(id, out string? className))
        {
            return className;
        }

        if (instanceClasses.TryGetValue(id, out IntPtr classId) &&
            classNames.TryGetValue(classId, out string? instanceClass))
        {
            return instanceClass + "#" + id.ToString("X", CultureInfo.InvariantCulture);
        }

        if (id == TargetInstance)
        {
            return "Target";
        }

        if (id == StatusItem)
        {
            return "StatusItem";
        }

        if (id == StatusButton)
        {
            return "StatusButton";
        }

        return "Object#" + id.ToString("X", CultureInfo.InvariantCulture);
    }
}
