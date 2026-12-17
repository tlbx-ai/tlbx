#if WINDOWS
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

/// <summary>
/// NativeAOT-safe (zero BuiltInComInteropSupport) Windows UI Automation client via direct COM vtable calls.
/// Enumerates interactive controls for Set-of-Marks and supports cursor-less UIA Invoke/Toggle/Select.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe class WindowsUiAutomation
{
    private const uint COINIT_MULTITHREADED = 0x0;
    private const uint CLSCTX_INPROC_SERVER = 0x1;
    private const int TreeScope_Subtree = 0x7;

    private const int UIA_InvokePatternId = 10000;
    private const int UIA_ValuePatternId = 10002;
    private const int UIA_SelectionItemPatternId = 10010;
    private const int UIA_TogglePatternId = 10015;

    private static readonly Guid CLSID_CUIAutomation = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");
    private static readonly Guid IID_IUIAutomation = new("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE");
    private static readonly Guid IID_IUIAutomationInvokePattern = new("FB377FBE-8EA6-46D5-9C73-6499642D3059");
    private static readonly Guid IID_IUIAutomationValuePattern = new("A94CD8B1-0844-4CD6-9D2D-640537AB39E9");
    private static readonly Guid IID_IUIAutomationTogglePattern = new("94CF8058-9B8D-4AB9-8BFD-4CD0A33C8C70");
    private static readonly Guid IID_IUIAutomationSelectionItemPattern = new("A8EFA66A-0FDA-421A-9194-38021F3578EA");

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseFn(nint self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetOutPtrFn(nint self, out nint outPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ElementFromHandleFn(nint self, nint hwnd, out nint element);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ElementFromPointFn(nint self, WindowsComputerUseNative.POINT pt, out nint element);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FindAllFn(nint self, int scope, nint condition, out nint array);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetIntFn(nint self, out int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetElementAtFn(nint self, int index, out nint element);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetRectFn(nint self, out RECT rect);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPatternAsFn(nint self, int patternId, ref Guid riid, out nint pattern);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ActionNoArgsFn(nint self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetValueFn(nint self, nint bstrVal);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    [DllImport("oleaut32.dll")]
    private static extern void SysFreeString(nint bstr);

    private static TDelegate Vtbl<TDelegate>(nint obj, int slot) where TDelegate : Delegate
    {
        var vtbl = *(nint**)obj;
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(vtbl[slot]);
    }

    private static void ComRelease(nint obj)
    {
        if (obj == nint.Zero) return;
        _ = Vtbl<ReleaseFn>(obj, 2)(obj);
    }

    private static string ReadAndFreeBstr(nint bstr)
    {
        if (bstr == nint.Zero) return string.Empty;
        try
        {
            return Marshal.PtrToStringBSTR(bstr) ?? string.Empty;
        }
        finally
        {
            SysFreeString(bstr);
        }
    }

    private static T RunInCom<T>(Func<nint, T> action, T fallback)
    {
        var initHr = CoInitializeEx(nint.Zero, COINIT_MULTITHREADED);
        var needUninit = initHr is 0 or 1;
        nint automation = nint.Zero;
        try
        {
            var hr = CoCreateInstance(CLSID_CUIAutomation, nint.Zero, CLSCTX_INPROC_SERVER, IID_IUIAutomation, out automation);
            if (hr < 0 || automation == nint.Zero)
            {
                return fallback;
            }
            return action(automation);
        }
        catch
        {
            return fallback;
        }
        finally
        {
            ComRelease(automation);
            if (needUninit)
            {
                CoUninitialize();
            }
        }
    }

    internal static List<ComputerUiNode> GetUiTree(string? windowId, int maxNodes = 60)
    {
        var limit = Math.Clamp(maxNodes, 1, 150);
        return RunInCom(automation =>
        {
            nint root = nint.Zero;
            nint cond = nint.Zero;
            nint array = nint.Zero;
            try
            {
                var hwnd = !string.IsNullOrWhiteSpace(windowId)
                    ? WindowsComputerUseNative.ParseWindowId(windowId)
                    : nint.Zero;

                if (hwnd != nint.Zero)
                {
                    if (Vtbl<ElementFromHandleFn>(automation, 6)(automation, hwnd, out root) < 0 || root == nint.Zero)
                        return [];
                }
                else
                {
                    var fgId = WindowsComputerUseNative.GetFocusedWindowId();
                    var fgHwnd = !string.IsNullOrWhiteSpace(fgId) ? WindowsComputerUseNative.ParseWindowId(fgId) : nint.Zero;
                    if (fgHwnd != nint.Zero)
                    {
                        if (Vtbl<ElementFromHandleFn>(automation, 6)(automation, fgHwnd, out root) < 0 || root == nint.Zero)
                            return [];
                    }
                    else
                    {
                        if (Vtbl<GetOutPtrFn>(automation, 5)(automation, out root) < 0 || root == nint.Zero)
                            return [];
                    }
                }

                // CreateTrueCondition (slot 21)
                if (Vtbl<GetOutPtrFn>(automation, 21)(automation, out cond) < 0 || cond == nint.Zero)
                {
                    return [];
                }

                // FindAll(TreeScope_Subtree, cond, out array) (slot 6)
                if (Vtbl<FindAllFn>(root, 6)(root, TreeScope_Subtree, cond, out array) < 0 || array == nint.Zero)
                {
                    return [];
                }

                if (Vtbl<GetIntFn>(array, 3)(array, out var len) < 0 || len <= 0)
                {
                    return [];
                }

                var getElementAt = Vtbl<GetElementAtFn>(array, 4);
                var nodes = new List<ComputerUiNode>(Math.Min(limit, len));
                var seenRects = new HashSet<(int, int, int, int)>();
                var scanCap = Math.Min(len, 600);

                for (var i = 0; i < scanCap && nodes.Count < limit; i++)
                {
                    if (getElementAt(array, i, out var elem) < 0 || elem == nint.Zero)
                    {
                        continue;
                    }

                    try
                    {
                        if (Vtbl<GetIntFn>(elem, 38)(elem, out var isOffscreen) == 0 && isOffscreen != 0)
                        {
                            continue;
                        }

                        _ = Vtbl<GetIntFn>(elem, 21)(elem, out var controlTypeId);
                        if (!IsInteractiveControlType(controlTypeId))
                        {
                            continue;
                        }

                        if (Vtbl<GetRectFn>(elem, 43)(elem, out var rect) < 0)
                        {
                            continue;
                        }
                        var w = rect.Right - rect.Left;
                        var h = rect.Bottom - rect.Top;
                        if (w < 6 || h < 6 || w > 3840 || h > 2160)
                        {
                            continue;
                        }

                        if (!seenRects.Add((rect.Left, rect.Top, w, h)))
                        {
                            continue;
                        }

                        _ = Vtbl<GetOutPtrFn>(elem, 23)(elem, out var nameBstr);
                        var name = ReadAndFreeBstr(nameBstr).Trim();

                        _ = Vtbl<GetOutPtrFn>(elem, 29)(elem, out var autoIdBstr);
                        var autoId = ReadAndFreeBstr(autoIdBstr).Trim();

                        if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(autoId))
                        {
                            continue;
                        }

                        var isEnabled = 1;
                        _ = Vtbl<GetIntFn>(elem, 28)(elem, out isEnabled);

                        var canInvoke = HasInvocablePattern(elem);
                        var (valText, canSetVal) = ReadValuePatternInfo(elem);
                        var bounds = new ComputerRect { X = rect.Left, Y = rect.Top, Width = w, Height = h };
                        nodes.Add(new ComputerUiNode
                        {
                            Mark = nodes.Count + 1,
                            Name = name.Length > 120 ? name[..120] : name,
                            ControlType = MapControlTypeName(controlTypeId),
                            AutomationId = string.IsNullOrEmpty(autoId) ? null : autoId,
                            Value = string.IsNullOrEmpty(valText) ? null : (valText.Length > 160 ? valText[..160] : valText),
                            Bounds = bounds,
                            CenterX = bounds.X + (bounds.Width / 2),
                            CenterY = bounds.Y + (bounds.Height / 2),
                            IsEnabled = isEnabled != 0,
                            CanInvoke = canInvoke,
                            CanSetValue = canSetVal
                        });
                    }
                    finally
                    {
                        ComRelease(elem);
                    }
                }

                return nodes;
            }
            finally
            {
                ComRelease(array);
                ComRelease(cond);
                ComRelease(root);
            }
        }, []);
    }

    internal static bool TryInvokeAtPoint(int screenX, int screenY)
    {
        return RunInCom(automation =>
        {
            nint elem = nint.Zero;
            try
            {
                var pt = new WindowsComputerUseNative.POINT { X = screenX, Y = screenY };
                if (Vtbl<ElementFromPointFn>(automation, 7)(automation, pt, out elem) < 0 || elem == nint.Zero)
                {
                    return false;
                }

                return TryInvokeElement(elem);
            }
            finally
            {
                ComRelease(elem);
            }
        }, false);
    }

    internal static bool TrySetValueAtPoint(int screenX, int screenY, string value)
    {
        return RunInCom(automation =>
        {
            nint elem = nint.Zero;
            nint pat = nint.Zero;
            nint bstr = nint.Zero;
            try
            {
                var pt = new WindowsComputerUseNative.POINT { X = screenX, Y = screenY };
                if (Vtbl<ElementFromPointFn>(automation, 7)(automation, pt, out elem) < 0 || elem == nint.Zero)
                {
                    return false;
                }

                var localIid = IID_IUIAutomationValuePattern;
                if (Vtbl<GetPatternAsFn>(elem, 14)(elem, UIA_ValuePatternId, ref localIid, out pat) < 0 || pat == nint.Zero)
                {
                    return false;
                }

                if (Vtbl<GetIntFn>(pat, 5)(pat, out var isReadOnly) == 0 && isReadOnly != 0)
                {
                    return false;
                }

                bstr = Marshal.StringToBSTR(value ?? string.Empty);
                return Vtbl<SetValueFn>(pat, 3)(pat, bstr) >= 0;
            }
            finally
            {
                if (bstr != nint.Zero) Marshal.FreeBSTR(bstr);
                ComRelease(pat);
                ComRelease(elem);
            }
        }, false);
    }

    private static (string? Value, bool CanSetValue) ReadValuePatternInfo(nint elem)
    {
        var localIid = IID_IUIAutomationValuePattern;
        if (Vtbl<GetPatternAsFn>(elem, 14)(elem, UIA_ValuePatternId, ref localIid, out var pat) < 0 || pat == nint.Zero)
        {
            return (null, false);
        }

        try
        {
            _ = Vtbl<GetOutPtrFn>(pat, 4)(pat, out var valBstr);
            var val = ReadAndFreeBstr(valBstr).Trim();
            var isReadOnly = 1;
            _ = Vtbl<GetIntFn>(pat, 5)(pat, out isReadOnly);
            return (val, isReadOnly == 0);
        }
        finally
        {
            ComRelease(pat);
        }
    }

    private static bool HasInvocablePattern(nint elem)
    {
        var getPat = Vtbl<GetPatternAsFn>(elem, 14);
        foreach (var (patternId, iid) in GetInvocablePatterns())
        {
            var localIid = iid;
            if (getPat(elem, patternId, ref localIid, out var pat) >= 0 && pat != nint.Zero)
            {
                ComRelease(pat);
                return true;
            }
        }
        return false;
    }

    private static bool TryInvokeElement(nint elem)
    {
        var getPat = Vtbl<GetPatternAsFn>(elem, 14);
        foreach (var (patternId, iid) in GetInvocablePatterns())
        {
            var localIid = iid;
            if (getPat(elem, patternId, ref localIid, out var pat) >= 0 && pat != nint.Zero)
            {
                try
                {
                    if (Vtbl<ActionNoArgsFn>(pat, 3)(pat) >= 0)
                    {
                        return true;
                    }
                }
                finally
                {
                    ComRelease(pat);
                }
            }
        }
        return false;
    }

    private static (int PatternId, Guid Iid)[] GetInvocablePatterns() =>
    [
        (UIA_InvokePatternId, IID_IUIAutomationInvokePattern),
        (UIA_TogglePatternId, IID_IUIAutomationTogglePattern),
        (UIA_SelectionItemPatternId, IID_IUIAutomationSelectionItemPattern)
    ];

    private static bool IsInteractiveControlType(int controlTypeId) => controlTypeId is
        50000 or 50002 or 50003 or 50004 or 50005 or 50007 or 50011 or 50013 or 50015 or 50019 or 50020 or 50024 or 50031;

    private static string MapControlTypeName(int controlTypeId) => controlTypeId switch
    {
        50000 => "Button",
        50002 => "CheckBox",
        50003 => "ComboBox",
        50004 => "Edit",
        50005 => "Hyperlink",
        50007 => "ListItem",
        50011 => "MenuItem",
        50013 => "RadioButton",
        50015 => "Slider",
        50019 => "TabItem",
        50020 => "Text",
        50024 => "TreeItem",
        50031 => "SplitButton",
        _ => "Control"
    };
}
#endif
