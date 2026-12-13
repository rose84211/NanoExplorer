using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace NanoExplorer.Interop
{
    /// <summary>
    /// 一个"看起来像浏览器窗口"的最小 COM 对象，只为了让外部工具能从
    /// IShellWindows 集合里问出"这个窗口现在在哪个目录"。
    ///
    /// 关键只有三样：get_HWND（工具靠它把条目和前台窗口对上）、
    /// get_LocationURL / get_LocationName（问路径）、以及 GetIDsOfNames/Invoke
    /// （万一对方走的是后期绑定而不是直接 QI 接口）。
    /// 其余方法一律 E_NOTIMPL —— 我们不是真浏览器，别假装是。
    ///
    /// 虚表顺序严格照 SDK 的 ExDisp.h（IWebBrowser2Vtbl，共 71 槽）：顺序错一个，
    /// 对方按偏移调过来就会落到别的方法上，所以这里连 IDispatch 那四个槽都显式列出来。
    /// </summary>
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class ShellBrowserShim : IWebBrowser2Shim, IDispatchShim
    {
        private const int S_OK = 0;
        private const int E_NOTIMPL = unchecked((int)0x80004001);
        private const int DISP_E_UNKNOWNNAME = unchecked((int)0x80020006);
        private const int DISP_E_MEMBERNOTFOUND = unchecked((int)0x80020003);
        private const int DISPID_UNKNOWN = -1;

        private const short VT_I4 = 3;
        private const short VT_BSTR = 8;
        private const short VT_BOOL = 11;

        private readonly IntPtr _hwnd;
        private int _queriedOnce;

        public ShellBrowserShim(IntPtr hwnd, Func<string> pathProvider)
        {
            _hwnd = hwnd;
            PathProvider = pathProvider;
        }

        /// <summary>每次被问都重新取：这样切标签、导航完都不用重新注册。</summary>
        public Func<string> PathProvider { get; set; }

        private string CurrentPath
        {
            get
            {
                try
                {
                    Func<string> provider = PathProvider;
                    string path = provider == null ? null : provider();
                    return string.IsNullOrEmpty(path) ? string.Empty : path;
                }
                catch (Exception)
                {
                    return string.Empty;
                }
            }
        }

        private void LogQuery(string what)
        {
            if (System.Threading.Interlocked.Exchange(ref _queriedOnce, 1) == 0)
            {
                App.Diag("外部工具来问当前目录了（" + what + " → " + CurrentPath + "）");
            }
        }

        #region 值得实现的那几个

        [PreserveSig]
        public int get_HWND(out int pHWND)
        {
            pHWND = _hwnd.ToInt32();
            LogQuery("get_HWND");
            return S_OK;
        }

        [PreserveSig]
        public int get_LocationURL([MarshalAs(UnmanagedType.BStr)] out string LocationURL)
        {
            // 必须跟资源管理器一模一样：这里给的是 file:///C:/Users/... 这种 URL，
            // 不是本地路径。曾经图省事直接给 "C:\Users\..."，看着"少一层转换"，
            // 实际是错的 —— 外部工具（Listary、Quicker 之类）拿到后会当 URL 解析，
            // 裸路径解析失败，于是"问得到但用不上"。LocationName 才是显示名。
            LocationURL = ToFileUrl(CurrentPath);
            LogQuery("get_LocationURL");
            return S_OK;
        }

        /// <summary>
        /// 本地路径 → file:///C:/.../（末尾带斜杠，和资源管理器一致）。
        /// 非文件系统路径（"此电脑"、回收站、库这类以 ::{GUID} 开头的）原样返回，
        /// 因为它们本来就不是文件 URL，硬转会得到一个打不开的地址。
        /// </summary>
        private static string ToFileUrl(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            if (path.StartsWith("::", StringComparison.Ordinal)) return path;
            if (path.IndexOf("://", StringComparison.Ordinal) > 0) return path;

            try
            {
                string full = path;
                if (full.Length >= 3 && full[1] == ':' && (full[2] == '\\' || full[2] == '/'))
                {
                    // 盘符路径：确保是绝对路径且以分隔符结尾（Uri 才会给出末尾斜杠）
                    if (!System.IO.Path.IsPathRooted(full)) full = System.IO.Path.GetFullPath(full);
                    if (!full.EndsWith("\\", StringComparison.Ordinal) &&
                        !full.EndsWith("/", StringComparison.Ordinal))
                    {
                        full += "\\";
                    }
                    return new Uri(full).AbsoluteUri;
                }
                return path;
            }
            catch (Exception)
            {
                return path;
            }
        }

        [PreserveSig]
        public int get_LocationName([MarshalAs(UnmanagedType.BStr)] out string LocationName)
        {
            string path = CurrentPath;
            LocationName = string.IsNullOrEmpty(path) ? string.Empty : LastSegment(path);
            LogQuery("get_LocationName");
            return S_OK;
        }

        [PreserveSig]
        public int get_Type([MarshalAs(UnmanagedType.BStr)] out string Type)
        {
            Type = "Windows Explorer";
            return S_OK;
        }

        [PreserveSig]
        public int get_Name([MarshalAs(UnmanagedType.BStr)] out string Name)
        {
            Name = "Windows Explorer";
            return S_OK;
        }

        [PreserveSig]
        public int get_TopLevelContainer([MarshalAs(UnmanagedType.VariantBool)] out bool pBool)
        {
            pBool = true;
            return S_OK;
        }

        [PreserveSig]
        public int get_ReadyState(out int plReadyState)
        {
            plReadyState = 4;   // READYSTATE_COMPLETE
            return S_OK;
        }

        [PreserveSig]
        public int get_Busy([MarshalAs(UnmanagedType.VariantBool)] out bool pBool)
        {
            pBool = false;
            return S_OK;
        }

        [PreserveSig]
        public int get_Visible([MarshalAs(UnmanagedType.VariantBool)] out bool pBool)
        {
            pBool = true;
            return S_OK;
        }

        [PreserveSig]
        public int get_Left(out int pl) { pl = 0; return S_OK; }

        [PreserveSig]
        public int get_Top(out int pl) { pl = 0; return S_OK; }

        [PreserveSig]
        public int get_Width(out int pl) { pl = 0; return S_OK; }

        [PreserveSig]
        public int get_Height(out int pl) { pl = 0; return S_OK; }

        private static string LastSegment(string path)
        {
            string trimmed = path.Length > 3
                ? path.TrimEnd('\\')
                : path;
            int index = trimmed.LastIndexOf('\\');
            return index >= 0 && index < trimmed.Length - 1 ? trimmed.Substring(index + 1) : trimmed;
        }

        #endregion

        #region 后期绑定：名字 → dispid → 值

        // 名字和 dispid 的对应关系只在本对象内部自洽就够用：
        // 对方一定是先调 GetIDsOfNames 拿 dispid，再把同一个 dispid 传回 Invoke。
        private static readonly Dictionary<string, int> NameToDispId =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                { "LocationURL", 1 },
                { "LocationName", 2 },
                { "HWND", 3 },
                { "Type", 4 },
                { "Name", 5 },
                { "ReadyState", 6 },
                { "Busy", 7 },
                { "Visible", 8 },
                { "TopLevelContainer", 9 }
            };

        [PreserveSig]
        public int GetTypeInfoCount(out uint pctinfo)
        {
            pctinfo = 0;
            return S_OK;
        }

        [PreserveSig]
        public int GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo)
        {
            ppTInfo = IntPtr.Zero;
            return E_NOTIMPL;
        }

        [PreserveSig]
        public int GetIDsOfNames(
            ref Guid riid,
            [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr, SizeParamIndex = 2)] string[] rgszNames,
            uint cNames, uint lcid,
            [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] int[] rgDispId)
        {
            if (rgszNames == null || rgDispId == null) return E_NOTIMPL;

            int result = S_OK;
            for (int i = 0; i < cNames && i < rgszNames.Length && i < rgDispId.Length; i++)
            {
                int id;
                if (rgszNames[i] != null && NameToDispId.TryGetValue(rgszNames[i], out id))
                {
                    rgDispId[i] = id;
                }
                else
                {
                    rgDispId[i] = DISPID_UNKNOWN;
                    result = DISP_E_UNKNOWNNAME;
                }
            }
            return result;
        }

        [PreserveSig]
        public int Invoke(
            int dispIdMember, ref Guid riid, uint lcid, ushort wFlags,
            IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr)
        {
            switch (dispIdMember)
            {
                case 1: WriteBstr(pVarResult, CurrentPath); return S_OK;
                case 2: WriteBstr(pVarResult, LastSegment(CurrentPath)); return S_OK;
                case 3: WriteInt32(pVarResult, _hwnd.ToInt32()); return S_OK;
                case 4: WriteBstr(pVarResult, "Windows Explorer"); return S_OK;
                case 5: WriteBstr(pVarResult, "Windows Explorer"); return S_OK;
                case 6: WriteInt32(pVarResult, 4); return S_OK;
                case 7: WriteBool(pVarResult, false); return S_OK;
                case 8: WriteBool(pVarResult, true); return S_OK;
                case 9: WriteBool(pVarResult, true); return S_OK;
                default: return DISP_E_MEMBERNOTFOUND;
            }
        }

        // VARIANT 布局：vt 在 0，保留 6 字节，数据从 8 开始
        private static void ClearVariant(IntPtr pVarResult, short vt)
        {
            if (pVarResult == IntPtr.Zero) return;
            Marshal.WriteInt16(pVarResult, 0, vt);
            Marshal.WriteInt16(pVarResult, 2, 0);
            Marshal.WriteInt32(pVarResult, 4, 0);
        }

        private static void WriteBstr(IntPtr pVarResult, string value)
        {
            if (pVarResult == IntPtr.Zero) return;
            ClearVariant(pVarResult, VT_BSTR);
            Marshal.WriteIntPtr(pVarResult, 8, Marshal.StringToBSTR(value ?? string.Empty));
        }

        private static void WriteInt32(IntPtr pVarResult, int value)
        {
            if (pVarResult == IntPtr.Zero) return;
            ClearVariant(pVarResult, VT_I4);
            Marshal.WriteInt32(pVarResult, 8, value);
        }

        private static void WriteBool(IntPtr pVarResult, bool value)
        {
            if (pVarResult == IntPtr.Zero) return;
            ClearVariant(pVarResult, VT_BOOL);
            Marshal.WriteInt16(pVarResult, 8, (short)(value ? -1 : 0));
            Marshal.WriteInt16(pVarResult, 10, 0);
        }

        #endregion

        #region IDispatch（显式实现一份）

        // 外壳（IShellWindows 的本地服务器）会先 QI 一次 IID_IDispatch，拿不到就整个 Register
        // 失败（实测返回 E_NOINTERFACE）。ClassInterface.None 的托管类不会自动提供 IDispatch，
        // .NET Framework 里也没有现成的 IDispatch 托管接口（那是 .NET Core 才有的），
        // 所以自己声明一个 IID 相同、虚表顺序相同的最小接口，把调用转给上面的方法。

        [PreserveSig]
        int IDispatchShim.GetTypeInfoCount(out uint pctinfo)
        {
            return GetTypeInfoCount(out pctinfo);
        }

        [PreserveSig]
        int IDispatchShim.GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo)
        {
            return GetTypeInfo(iTInfo, lcid, out ppTInfo);
        }

        [PreserveSig]
        int IDispatchShim.GetIDsOfNames(ref Guid riid, string[] rgszNames, uint cNames, uint lcid, int[] rgDispId)
        {
            return GetIDsOfNames(ref riid, rgszNames, cNames, lcid, rgDispId);
        }

        [PreserveSig]
        int IDispatchShim.Invoke(int dispIdMember, ref Guid riid, uint lcid, ushort wFlags,
            IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr)
        {
            return Invoke(dispIdMember, ref riid, lcid, wFlags, pDispParams, pVarResult, pExcepInfo, puArgErr);
        }

        #endregion

        #region 其余槽位：明确不支持

        [PreserveSig] public int GoBack() { return E_NOTIMPL; }
        [PreserveSig] public int GoForward() { return E_NOTIMPL; }
        [PreserveSig] public int GoHome() { return E_NOTIMPL; }
        [PreserveSig] public int GoSearch() { return E_NOTIMPL; }

        [PreserveSig]
        public int Navigate([MarshalAs(UnmanagedType.BStr)] string URL,
            IntPtr Flags, IntPtr TargetFrameName, IntPtr PostData, IntPtr Headers) { return E_NOTIMPL; }

        [PreserveSig] public int Refresh() { return E_NOTIMPL; }
        [PreserveSig] public int Refresh2(IntPtr Level) { return E_NOTIMPL; }
        [PreserveSig] public int Stop() { return E_NOTIMPL; }
        [PreserveSig] public int get_Application(out IntPtr ppDisp) { ppDisp = IntPtr.Zero; return E_NOTIMPL; }
        [PreserveSig] public int get_Parent(out IntPtr ppDisp) { ppDisp = IntPtr.Zero; return E_NOTIMPL; }
        [PreserveSig] public int get_Container(out IntPtr ppDisp) { ppDisp = IntPtr.Zero; return E_NOTIMPL; }
        [PreserveSig] public int get_Document(out IntPtr ppDisp) { ppDisp = IntPtr.Zero; return E_NOTIMPL; }

        [PreserveSig] public int put_Left(int Left) { return E_NOTIMPL; }
        [PreserveSig] public int put_Top(int Top) { return E_NOTIMPL; }
        [PreserveSig] public int put_Width(int Width) { return E_NOTIMPL; }
        [PreserveSig] public int put_Height(int Height) { return E_NOTIMPL; }

        [PreserveSig] public int Quit() { return E_NOTIMPL; }
        [PreserveSig] public int ClientToWindow(ref int pcx, ref int pcy) { return E_NOTIMPL; }
        [PreserveSig] public int PutProperty([MarshalAs(UnmanagedType.BStr)] string Property, IntPtr vtValue) { return E_NOTIMPL; }
        [PreserveSig] public int GetProperty([MarshalAs(UnmanagedType.BStr)] string Property, out IntPtr pvtValue) { pvtValue = IntPtr.Zero; return E_NOTIMPL; }
        [PreserveSig] public int get_FullName([MarshalAs(UnmanagedType.BStr)] out string FullName) { FullName = string.Empty; return E_NOTIMPL; }
        [PreserveSig] public int get_Path([MarshalAs(UnmanagedType.BStr)] out string Path) { Path = string.Empty; return E_NOTIMPL; }
        [PreserveSig] public int put_Visible([MarshalAs(UnmanagedType.VariantBool)] bool Value) { return E_NOTIMPL; }
        [PreserveSig] public int get_StatusBar([MarshalAs(UnmanagedType.VariantBool)] out bool pBool) { pBool = false; return E_NOTIMPL; }
        [PreserveSig] public int put_StatusBar([MarshalAs(UnmanagedType.VariantBool)] bool Value) { return E_NOTIMPL; }
        [PreserveSig] public int get_StatusText([MarshalAs(UnmanagedType.BStr)] out string StatusText) { StatusText = string.Empty; return E_NOTIMPL; }
        [PreserveSig] public int put_StatusText([MarshalAs(UnmanagedType.BStr)] string StatusText) { return E_NOTIMPL; }
        [PreserveSig] public int get_ToolBar(out int Value) { Value = 0; return E_NOTIMPL; }
        [PreserveSig] public int put_ToolBar(int Value) { return E_NOTIMPL; }
        [PreserveSig] public int get_MenuBar(out int Value) { Value = 0; return E_NOTIMPL; }
        [PreserveSig] public int put_MenuBar(int Value) { return E_NOTIMPL; }
        [PreserveSig] public int get_FullScreen([MarshalAs(UnmanagedType.VariantBool)] out bool pbFullScreen) { pbFullScreen = false; return E_NOTIMPL; }
        [PreserveSig] public int put_FullScreen([MarshalAs(UnmanagedType.VariantBool)] bool bFullScreen) { return E_NOTIMPL; }

        [PreserveSig]
        public int Navigate2(IntPtr URL, IntPtr Flags, IntPtr TargetFrameName, IntPtr PostData, IntPtr Headers) { return E_NOTIMPL; }

        [PreserveSig] public int QueryStatusWB(int cmdID, out int pcmdf) { pcmdf = 0; return E_NOTIMPL; }

        [PreserveSig]
        public int ExecWB(int cmdID, int cmdexecopt, IntPtr pvaIn, IntPtr pvaOut) { return E_NOTIMPL; }

        [PreserveSig]
        public int ShowBrowserBar(IntPtr pvaClsid, IntPtr pvarShow, IntPtr pvarSize) { return E_NOTIMPL; }

        [PreserveSig] public int get_Offline([MarshalAs(UnmanagedType.VariantBool)] out bool pbOffline) { pbOffline = false; return E_NOTIMPL; }
        [PreserveSig] public int put_Offline([MarshalAs(UnmanagedType.VariantBool)] bool bOffline) { return E_NOTIMPL; }
        [PreserveSig] public int get_Silent([MarshalAs(UnmanagedType.VariantBool)] out bool pbSilent) { pbSilent = false; return E_NOTIMPL; }
        [PreserveSig] public int put_Silent([MarshalAs(UnmanagedType.VariantBool)] bool bSilent) { return E_NOTIMPL; }
        [PreserveSig] public int get_RegisterAsBrowser([MarshalAs(UnmanagedType.VariantBool)] out bool pbRegister) { pbRegister = false; return E_NOTIMPL; }
        [PreserveSig] public int put_RegisterAsBrowser([MarshalAs(UnmanagedType.VariantBool)] bool bRegister) { return E_NOTIMPL; }
        [PreserveSig] public int get_RegisterAsDropTarget([MarshalAs(UnmanagedType.VariantBool)] out bool pbRegister) { pbRegister = false; return E_NOTIMPL; }
        [PreserveSig] public int put_RegisterAsDropTarget([MarshalAs(UnmanagedType.VariantBool)] bool bRegister) { return E_NOTIMPL; }
        [PreserveSig] public int get_TheaterMode([MarshalAs(UnmanagedType.VariantBool)] out bool pbRegister) { pbRegister = false; return E_NOTIMPL; }
        [PreserveSig] public int put_TheaterMode([MarshalAs(UnmanagedType.VariantBool)] bool bRegister) { return E_NOTIMPL; }
        [PreserveSig] public int get_AddressBar([MarshalAs(UnmanagedType.VariantBool)] out bool Value) { Value = false; return E_NOTIMPL; }
        [PreserveSig] public int put_AddressBar([MarshalAs(UnmanagedType.VariantBool)] bool Value) { return E_NOTIMPL; }
        [PreserveSig] public int get_Resizable([MarshalAs(UnmanagedType.VariantBool)] out bool Value) { Value = false; return E_NOTIMPL; }
        [PreserveSig] public int put_Resizable([MarshalAs(UnmanagedType.VariantBool)] bool Value) { return E_NOTIMPL; }

        #endregion
    }

    /// <summary>
    /// IID_IDispatch 的最小托管声明：只为让 CCW 在被问 IID_IDispatch 时能答上话。
    /// 虚表顺序就是 IDispatch 的四个方法，顺序不能动。
    /// </summary>
    [ComVisible(true)]
    [Guid("00020400-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDispatchShim
    {
        [PreserveSig] int GetTypeInfoCount(out uint pctinfo);
        [PreserveSig] int GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo);

        [PreserveSig]
        int GetIDsOfNames(ref Guid riid,
            [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr, SizeParamIndex = 2)] string[] rgszNames,
            uint cNames, uint lcid,
            [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] int[] rgDispId);

        [PreserveSig]
        int Invoke(int dispIdMember, ref Guid riid, uint lcid, ushort wFlags,
            IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr);
    }

    /// <summary>
    /// IWebBrowser2 的托管声明，IID 与虚表顺序按 SDK 的 ExDisp.h 原样搬过来
    /// （含 IDispatch 的四个槽，否则 QI 到 IWebBrowser2 之后按偏移调用会错位）。
    /// 只用于让外部工具拿到一个能问 LocationURL 的句柄，不实现真正的浏览器行为。
    /// </summary>
    [ComVisible(true)]
    [Guid("D30C1661-CDAF-11D0-8A3E-00C04FC9E26E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWebBrowser2Shim
    {
        // ---- IDispatch ----
        [PreserveSig] int GetTypeInfoCount(out uint pctinfo);
        [PreserveSig] int GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo);

        [PreserveSig]
        int GetIDsOfNames(ref Guid riid,
            [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr, SizeParamIndex = 2)] string[] rgszNames,
            uint cNames, uint lcid,
            [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] int[] rgDispId);

        [PreserveSig]
        int Invoke(int dispIdMember, ref Guid riid, uint lcid, ushort wFlags,
            IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr);

        // ---- IWebBrowser ----
        [PreserveSig] int GoBack();
        [PreserveSig] int GoForward();
        [PreserveSig] int GoHome();
        [PreserveSig] int GoSearch();
        [PreserveSig] int Navigate([MarshalAs(UnmanagedType.BStr)] string URL, IntPtr Flags, IntPtr TargetFrameName, IntPtr PostData, IntPtr Headers);
        [PreserveSig] int Refresh();
        [PreserveSig] int Refresh2(IntPtr Level);
        [PreserveSig] int Stop();
        [PreserveSig] int get_Application(out IntPtr ppDisp);
        [PreserveSig] int get_Parent(out IntPtr ppDisp);
        [PreserveSig] int get_Container(out IntPtr ppDisp);
        [PreserveSig] int get_Document(out IntPtr ppDisp);
        [PreserveSig] int get_TopLevelContainer([MarshalAs(UnmanagedType.VariantBool)] out bool pBool);
        [PreserveSig] int get_Type([MarshalAs(UnmanagedType.BStr)] out string Type);
        [PreserveSig] int get_Left(out int pl);
        [PreserveSig] int put_Left(int Left);
        [PreserveSig] int get_Top(out int pl);
        [PreserveSig] int put_Top(int Top);
        [PreserveSig] int get_Width(out int pl);
        [PreserveSig] int put_Width(int Width);
        [PreserveSig] int get_Height(out int pl);
        [PreserveSig] int put_Height(int Height);
        [PreserveSig] int get_LocationName([MarshalAs(UnmanagedType.BStr)] out string LocationName);
        [PreserveSig] int get_LocationURL([MarshalAs(UnmanagedType.BStr)] out string LocationURL);
        [PreserveSig] int get_Busy([MarshalAs(UnmanagedType.VariantBool)] out bool pBool);
        [PreserveSig] int Quit();

        // ---- IWebBrowserApp ----
        [PreserveSig] int ClientToWindow(ref int pcx, ref int pcy);
        [PreserveSig] int PutProperty([MarshalAs(UnmanagedType.BStr)] string Property, IntPtr vtValue);
        [PreserveSig] int GetProperty([MarshalAs(UnmanagedType.BStr)] string Property, out IntPtr pvtValue);
        [PreserveSig] int get_Name([MarshalAs(UnmanagedType.BStr)] out string Name);
        [PreserveSig] int get_HWND(out int pHWND);
        [PreserveSig] int get_FullName([MarshalAs(UnmanagedType.BStr)] out string FullName);
        [PreserveSig] int get_Path([MarshalAs(UnmanagedType.BStr)] out string Path);
        [PreserveSig] int get_Visible([MarshalAs(UnmanagedType.VariantBool)] out bool pBool);
        [PreserveSig] int put_Visible([MarshalAs(UnmanagedType.VariantBool)] bool Value);
        [PreserveSig] int get_StatusBar([MarshalAs(UnmanagedType.VariantBool)] out bool pBool);
        [PreserveSig] int put_StatusBar([MarshalAs(UnmanagedType.VariantBool)] bool Value);
        [PreserveSig] int get_StatusText([MarshalAs(UnmanagedType.BStr)] out string StatusText);
        [PreserveSig] int put_StatusText([MarshalAs(UnmanagedType.BStr)] string StatusText);
        [PreserveSig] int get_ToolBar(out int Value);
        [PreserveSig] int put_ToolBar(int Value);
        [PreserveSig] int get_MenuBar(out int Value);
        [PreserveSig] int put_MenuBar(int Value);
        [PreserveSig] int get_FullScreen([MarshalAs(UnmanagedType.VariantBool)] out bool pbFullScreen);
        [PreserveSig] int put_FullScreen([MarshalAs(UnmanagedType.VariantBool)] bool bFullScreen);
        [PreserveSig] int Navigate2(IntPtr URL, IntPtr Flags, IntPtr TargetFrameName, IntPtr PostData, IntPtr Headers);
        [PreserveSig] int QueryStatusWB(int cmdID, out int pcmdf);
        [PreserveSig] int ExecWB(int cmdID, int cmdexecopt, IntPtr pvaIn, IntPtr pvaOut);
        [PreserveSig] int ShowBrowserBar(IntPtr pvaClsid, IntPtr pvarShow, IntPtr pvarSize);

        // ---- IWebBrowser2 ----
        [PreserveSig] int get_ReadyState(out int plReadyState);
        [PreserveSig] int get_Offline([MarshalAs(UnmanagedType.VariantBool)] out bool pbOffline);
        [PreserveSig] int put_Offline([MarshalAs(UnmanagedType.VariantBool)] bool bOffline);
        [PreserveSig] int get_Silent([MarshalAs(UnmanagedType.VariantBool)] out bool pbSilent);
        [PreserveSig] int put_Silent([MarshalAs(UnmanagedType.VariantBool)] bool bSilent);
        [PreserveSig] int get_RegisterAsBrowser([MarshalAs(UnmanagedType.VariantBool)] out bool pbRegister);
        [PreserveSig] int put_RegisterAsBrowser([MarshalAs(UnmanagedType.VariantBool)] bool bRegister);
        [PreserveSig] int get_RegisterAsDropTarget([MarshalAs(UnmanagedType.VariantBool)] out bool pbRegister);
        [PreserveSig] int put_RegisterAsDropTarget([MarshalAs(UnmanagedType.VariantBool)] bool bRegister);
        [PreserveSig] int get_TheaterMode([MarshalAs(UnmanagedType.VariantBool)] out bool pbRegister);
        [PreserveSig] int put_TheaterMode([MarshalAs(UnmanagedType.VariantBool)] bool bRegister);
        [PreserveSig] int get_AddressBar([MarshalAs(UnmanagedType.VariantBool)] out bool Value);
        [PreserveSig] int put_AddressBar([MarshalAs(UnmanagedType.VariantBool)] bool Value);
        [PreserveSig] int get_Resizable([MarshalAs(UnmanagedType.VariantBool)] out bool Value);
        [PreserveSig] int put_Resizable([MarshalAs(UnmanagedType.VariantBool)] bool Value);
    }
}
