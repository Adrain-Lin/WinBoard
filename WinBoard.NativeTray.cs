using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace WinBoard {
    /// <summary>
    /// Reads every live notify-icon from the Explorer system tray toolbar so that
    /// WinBoard can forward left/right clicks to any application's tray icon,
    /// not just the small hard-coded whitelist.
    /// </summary>
    internal sealed class TrayIconInfo {
        public IntPtr Window;
        public uint Id;
        public uint ProcessId;
        public string ExecutablePath;
        public string Tooltip;
    }
    internal static class SystemTrayReader {
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]
        static extern IntPtr FindWindowW(string cls,string title);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]
        static extern IntPtr FindWindowExW(IntPtr parent,IntPtr after,string cls,string title);
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hwnd,uint msg,IntPtr wp,IntPtr lp);
        [DllImport("kernel32.dll")]
        static extern IntPtr OpenProcess(uint access,bool inherit,uint pid);
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")]
        static extern IntPtr VirtualAllocEx(IntPtr process,IntPtr address,UIntPtr size,uint type,uint protect);
        [DllImport("kernel32.dll")]
        static extern bool VirtualFreeEx(IntPtr process,IntPtr address,UIntPtr size,uint type);
        [DllImport("kernel32.dll")]
        static extern bool ReadProcessMemory(IntPtr process,IntPtr address,byte[] buffer,int size,out int read);
        [DllImport("kernel32.dll")]
        static extern bool WriteProcessMemory(IntPtr process,IntPtr address,byte[] buffer,int size,out int written);

        const uint TB_BUTTONCOUNT=0x0418;
        const uint TB_GETBUTTON=0x0417;
        const uint TB_GETBUTTONINFOW=0x043F;

        // TBBUTTON layout for 64-bit Explorer:
        //   int iBitmap (4) + int idCommand (4) + byte fsState (1) + byte fsStyle (1) + byte[6] padding
        //   + IntPtr dwData (8) + IntPtr iString (8) = 32 bytes total on x64.
        // On 32-bit: 20 bytes. We read up to 32 and handle both.
        const int TBBUTTON_SIZE_64=32;

        /// <summary>
        /// Enumerates the visible and overflow tray toolbars, reading each button's
        /// backing NOTIFYICONDATA fields (hWnd, uID) from Explorer's address space.
        /// </summary>
        public static List<TrayIconInfo> ReadAll(){
            var result=new List<TrayIconInfo>();
            // The visible tray area.
            var trayWnd=FindWindowW("Shell_TrayWnd",null);
            if(trayWnd!=IntPtr.Zero){
                var notify=FindWindowExW(trayWnd,IntPtr.Zero,"TrayNotifyWnd",null);
                if(notify!=IntPtr.Zero){
                    var pager=FindWindowExW(notify,IntPtr.Zero,"SysPager",null);
                    if(pager!=IntPtr.Zero){
                        var toolbar=FindWindowExW(pager,IntPtr.Zero,"ToolbarWindow32",null);
                        if(toolbar!=IntPtr.Zero)ReadToolbar(toolbar,result);
                    }
                }
            }
            // The overflow / "hidden icons" area.
            var overflow=FindWindowW("NotifyIconOverflowWindow",null);
            if(overflow!=IntPtr.Zero){
                var toolbar=FindWindowExW(overflow,IntPtr.Zero,"ToolbarWindow32",null);
                if(toolbar!=IntPtr.Zero)ReadToolbar(toolbar,result);
            }
            return result;
        }

        /// <summary>
        /// Find tray icons belonging to the given executable path.
        /// </summary>
        public static List<TrayIconInfo> FindByPath(string path){
            return ReadAll().FindAll(icon=>
                string.Equals(icon.ExecutablePath,path,StringComparison.OrdinalIgnoreCase));
        }

        static void ReadToolbar(IntPtr toolbar,List<TrayIconInfo> result){
            uint explorerPid;
            GetWindowThreadProcessId(toolbar,out explorerPid);
            // PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE | PROCESS_QUERY_INFORMATION
            IntPtr hProcess=OpenProcess(0x001F0FFF,false,explorerPid);
            if(hProcess==IntPtr.Zero)return;
            try{
                int count=(int)SendMessage(toolbar,TB_BUTTONCOUNT,IntPtr.Zero,IntPtr.Zero);
                if(count<=0||count>256)return;
                // Allocate memory in Explorer for the TBBUTTON struct.
                int allocSize=Math.Max(TBBUTTON_SIZE_64,512);
                IntPtr remoteMem=VirtualAllocEx(hProcess,IntPtr.Zero,new UIntPtr((uint)allocSize),0x1000,0x04);
                if(remoteMem==IntPtr.Zero)return;
                try{
                    bool is64=IntPtr.Size==8;
                    for(int i=0;i<count;i++){
                        // Send TB_GETBUTTON to fill the remote TBBUTTON struct.
                        SendMessage(toolbar,TB_GETBUTTON,new IntPtr(i),remoteMem);
                        var buffer=new byte[TBBUTTON_SIZE_64];
                        int read;
                        if(!ReadProcessMemory(hProcess,remoteMem,buffer,buffer.Length,out read)||read<20)continue;

                        // Parse TBBUTTON fields.
                        // int idCommand at offset 4.
                        // IntPtr dwData at offset 16 (x64) or offset 12 (x86).
                        int idCommand=BitConverter.ToInt32(buffer,4);
                        long dwData;
                        if(is64){
                            if(read<24)continue;
                            dwData=BitConverter.ToInt64(buffer,16);
                        }else{
                            dwData=BitConverter.ToInt32(buffer,12);
                        }
                        if(dwData==0)continue;

                        // dwData points to Explorer's internal TRAYDATA / NOTIFYICONDATA2 struct:
                        //   IntPtr hWnd  (offset 0, 8 bytes on x64 / 4 on x86)
                        //   uint   uID   (offset 8 on x64 / 4 on x86)
                        //   ...
                        // Then at offset 24 (x64) / 12 (x86): callback message.
                        // Then at further offset: NIF_* flags, tooltip, etc.
                        var trayData=new byte[is64?560:300];
                        if(!ReadProcessMemory(hProcess,new IntPtr(dwData),trayData,trayData.Length,out read))continue;
                        if(read<(is64?16:8))continue;

                        IntPtr iconWnd;uint iconId;uint callbackMsg;
                        if(is64){
                            iconWnd=new IntPtr(BitConverter.ToInt64(trayData,0));
                            iconId=BitConverter.ToUInt32(trayData,8);
                            callbackMsg=read>=16?BitConverter.ToUInt32(trayData,12):0;
                        }else{
                            iconWnd=new IntPtr(BitConverter.ToInt32(trayData,0));
                            iconId=BitConverter.ToUInt32(trayData,4);
                            callbackMsg=read>=12?BitConverter.ToUInt32(trayData,8):0;
                        }
                        if(iconWnd==IntPtr.Zero)continue;

                        uint iconPid;
                        GetWindowThreadProcessId(iconWnd,out iconPid);
                        string exePath=RunningApps.ProcessPath(iconPid);

                        // Read tooltip: at offset 36 (x64) / 24 (x86), up to 128 Unicode chars.
                        string tooltip="";
                        int tooltipOffset=is64?36:24;
                        if(read>tooltipOffset+2){
                            int maxLen=Math.Min(256,(read-tooltipOffset));
                            tooltip=System.Text.Encoding.Unicode.GetString(trayData,tooltipOffset,maxLen);
                            int nul=tooltip.IndexOf('\0');
                            if(nul>=0)tooltip=tooltip.Substring(0,nul);
                        }

                        result.Add(new TrayIconInfo{
                            Window=iconWnd,
                            Id=iconId,
                            ProcessId=iconPid,
                            ExecutablePath=exePath,
                            Tooltip=tooltip
                        });
                    }
                }finally{VirtualFreeEx(hProcess,remoteMem,UIntPtr.Zero,0x8000);}
            }finally{CloseHandle(hProcess);}
        }
    }

    internal static class ApplicationTray {
        [StructLayout(LayoutKind.Sequential)]
        struct TrayId { public int Size; public IntPtr Window; public uint Id; public Guid Guid; }
        [StructLayout(LayoutKind.Sequential)]
        struct TrayRect { public int Left,Top,Right,Bottom; }
        delegate bool EnumCallback(IntPtr window,IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumCallback callback,IntPtr data);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd,System.Text.StringBuilder name,int size);
        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(uint pid);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr hwnd,int cmd);
        [DllImport("user32.dll",SetLastError=true)] static extern bool PostMessage(IntPtr hwnd,uint msg,IntPtr wp,IntPtr lp);
        [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref TrayId id,out TrayRect rect);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]
        static extern IntPtr FindWindowExW(IntPtr parent,IntPtr after,string cls,string title);

        public static bool IsElectron(string path){
            if(string.Equals(Path.GetFileName(path),"Antigravity.exe",StringComparison.OrdinalIgnoreCase))return true;
            bool found=false;
            foreach(var parent in new[]{IntPtr.Zero,new IntPtr(-3)}){
                IntPtr window=IntPtr.Zero;
                while((window=FindWindowExW(parent,window,"Electron_NotifyIconHostWindow",null))!=IntPtr.Zero){
                    uint pid;GetWindowThreadProcessId(window,out pid);
                    if(string.Equals(RunningApps.ProcessPath(pid),path,StringComparison.OrdinalIgnoreCase)){found=true;break;}
                }
                if(found)break;
            }
            return found;
        }

        public static bool IsFlutterTrayPlugin(string path){
            string name=Path.GetFileName(path);
            bool supported=string.Equals(name,"XQNetwork.exe",StringComparison.OrdinalIgnoreCase)||
                string.Equals(name,"AweSun.exe",StringComparison.OrdinalIgnoreCase);
            return supported&&
                File.Exists(Path.Combine(Path.GetDirectoryName(path),"tray_manager_plugin.dll"));
        }

        public static bool IsTauri(string path){
            bool found=false;
            EnumWindows((window,data)=>{
                var cls=new System.Text.StringBuilder(64);
                GetClassName(window,cls,cls.Capacity);
                if(cls.ToString()!="tray_icon_app")return true;
                uint pid;GetWindowThreadProcessId(window,out pid);
                if(string.Equals(RunningApps.ProcessPath(pid),path,StringComparison.OrdinalIgnoreCase)){found=true;return false;}
                return true;
            },IntPtr.Zero);
            return found;
        }

        public static bool Supports(string path){
            if(string.IsNullOrEmpty(path))return false;
            return IsElectron(path)||IsFlutterTrayPlugin(path)||IsTauri(path);
        }

        public static bool Click(string path,bool menu){
            if(string.IsNullOrEmpty(path))return false;
            if(IsElectron(path))return ClickElectron(path,menu);
            if(IsFlutterTrayPlugin(path))return ClickFlutterPlugin(path,menu);
            if(IsTauri(path))return ClickTauri(path,menu);
            return false;
        }

        static bool ClickTauri(string path,bool menu){
            bool sent=false;
            EnumWindows((window,data)=>{
                var cls=new System.Text.StringBuilder(64);
                GetClassName(window,cls,cls.Capacity);
                if(cls.ToString()!="tray_icon_app")return true;
                uint pid;GetWindowThreadProcessId(window,out pid);
                if(!string.Equals(RunningApps.ProcessPath(pid),path,StringComparison.OrdinalIgnoreCase))return true;
                AllowSetForegroundWindow(pid);
                SetForegroundWindow(window);
                uint msg=0x0401;
                if(menu){
                    PostMessage(window,msg,new IntPtr(1),new IntPtr(0x0204));
                    PostMessage(window,msg,new IntPtr(1),new IntPtr(0x0205));
                }else{
                    PostMessage(window,msg,new IntPtr(1),new IntPtr(0x0201));
                    PostMessage(window,msg,new IntPtr(1),new IntPtr(0x0202));
                }
                sent=true;
                return !sent;
            },IntPtr.Zero);
            return sent;
        }

        static bool ClickFlutterPlugin(string path,bool menu){
            bool sent=false;
            EnumWindows((window,data)=>{
                var cls=new System.Text.StringBuilder(64);
                GetClassName(window,cls,cls.Capacity);
                if(cls.ToString()!="FLUTTER_RUNNER_WIN32_WINDOW")return true;
                uint pid;GetWindowThreadProcessId(window,out pid);
                if(!string.Equals(RunningApps.ProcessPath(pid),path,StringComparison.OrdinalIgnoreCase))return true;
                AllowSetForegroundWindow(pid);
                SetForegroundWindow(window);
                sent=PostMessage(window,0x0401,new IntPtr(1),new IntPtr(menu?0x0205:0x0202));
                return !sent;
            },IntPtr.Zero);
            return sent;
        }

        static bool ClickElectron(string path,bool menu){
            var ids=new System.Collections.Generic.HashSet<uint>();
            using(var root=Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings")){
                if(root!=null){
                    foreach(var name in root.GetSubKeyNames())using(var item=root.OpenSubKey(name)){
                        if(item==null||!string.Equals(item.GetValue("ExecutablePath") as string,path,StringComparison.OrdinalIgnoreCase))continue;
                        object uid=item.GetValue("UID");
                        if(uid is int)ids.Add(unchecked((uint)(int)uid));
                    }
                }
            }
            if(ids.Count==0)ids.Add(1);
            bool sent=false;
            foreach(var parent in new[]{IntPtr.Zero,new IntPtr(-3)}){
                IntPtr window=IntPtr.Zero;
                while((window=FindWindowExW(parent,window,"Electron_NotifyIconHostWindow",null))!=IntPtr.Zero){
                    uint pid;GetWindowThreadProcessId(window,out pid);
                    if(!string.Equals(RunningApps.ProcessPath(pid),path,StringComparison.OrdinalIgnoreCase))continue;
                    AllowSetForegroundWindow(pid);
                    SetForegroundWindow(window);
                    foreach(uint uid in ids){
                        if(menu){
                            PostMessage(window,0x8001,new IntPtr(uid),new IntPtr(0x0204)); // WM_RBUTTONDOWN
                            PostMessage(window,0x8001,new IntPtr(uid),new IntPtr(0x0205)); // WM_RBUTTONUP
                        }else{
                            PostMessage(window,0x8001,new IntPtr(uid),new IntPtr(0x0201)); // WM_LBUTTONDOWN
                            PostMessage(window,0x8001,new IntPtr(uid),new IntPtr(0x0202)); // WM_LBUTTONUP
                        }
                        sent=true;
                    }
                }
            }
            return sent;
        }

        public static bool ActivateAnyWindow(string path){
            bool activated=false;
            EnumWindows((w,lp)=>{
                uint pid;
                GetWindowThreadProcessId(w,out pid);
                string procPath=RunningApps.ProcessPath(pid);
                if(string.Equals(procPath,path,StringComparison.OrdinalIgnoreCase)){
                    var cls=new System.Text.StringBuilder(64);
                    GetClassName(w,cls,cls.Capacity);
                    string c=cls.ToString();
                    if(c=="tooltips_class32"||c.Contains("Message")||c=="IME"||c=="MSCTFIME UI"||c.Contains("Ghost"))return true;
                    AllowSetForegroundWindow(pid);
                    ShowWindowAsync(w,9); // SW_RESTORE
                    ShowWindowAsync(w,5); // SW_SHOW
                    SetForegroundWindow(w);
                    activated=true;
                    return false;
                }
                return true;
            },IntPtr.Zero);
            return activated;
        }
    }
    internal static class BackgroundApps {
        [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath(ref Guid id,uint flags,IntPtr token,out IntPtr path);
        static string ExpandPath(string value){
            if(string.IsNullOrWhiteSpace(value))return null;
            int slash=value.IndexOf('\\');
            Guid id;
            if(slash<=0||!Guid.TryParse(value.Substring(0,slash),out id))return Environment.ExpandEnvironmentVariables(value);
            IntPtr path;
            if(SHGetKnownFolderPath(ref id,0,IntPtr.Zero,out path)!=0)return null;
            try{return Path.Combine(Marshal.PtrToStringUni(path),value.Substring(slash+1));}
            finally{Marshal.FreeCoTaskMem(path);}
        }
        // Some vendors register their tray helper, but publish a different desktop launcher.
        internal static string DesktopExecutable(string owner){
            string folder=Path.GetDirectoryName(owner);
            string candidate=null;
            switch(Path.GetFileName(owner).ToLowerInvariant()){
                case "onenotem.exe":
                    candidate=Path.Combine(folder,"ONENOTE.EXE");
                    break;
                case "legion_haw.exe":
                    candidate=Path.Combine(folder,"legion_hid.exe");
                    break;
                case "baidunetdiskunite.exe":
                    if(folder.EndsWith(@"\module\BrowserEngine",StringComparison.OrdinalIgnoreCase))
                        candidate=Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(folder)),"BaiduNetdisk.exe");
                    break;
            }
            return candidate!=null&&File.Exists(candidate)?candidate:owner;
        }
        public static List<string> Read(string[] pinned){
            var live=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var process in Process.GetProcesses())using(process){
                string path=RunningApps.ProcessPath((uint)process.Id);
                if(path!=null)live.Add(path);
            }
            var result=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using(var root=Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings")){
                if(root!=null){
                    foreach(string name in root.GetSubKeyNames())using(var item=root.OpenSubKey(name)){
                        if(item==null)continue;
                        var path=ExpandPath(item.GetValue("ExecutablePath") as string);
                        if(live.Contains(path)&&!string.Equals(Path.GetFileName(path),"explorer.exe",StringComparison.OrdinalIgnoreCase))result.Add(path);
                    }
                }else result.UnionWith(pinned.Where(live.Contains));
            }
            return result.OrderBy(path=>Path.GetFileNameWithoutExtension(path),StringComparer.CurrentCultureIgnoreCase).ToList();
        }
    }
    public partial class Board {
        Popup backgroundPopup;
        bool wakingWeChat;
        async Task WakeWeChat(string executable){
            if(wakingWeChat)return;
            wakingWeChat=true;
            try{
                // Let WeChat restore its own Qt content. ShowWindow can expose
                // the native frame without resuming the hidden chat surface.
                Activate();
                System.Windows.Forms.SendKeys.SendWait("^%w");
                for(int attempt=0;attempt<15;attempt++){
                    await Task.Delay(100);
                    if(RunningApps.IsAppInForeground(executable))return;
                }
                MessageBox.Show(this,"未收到微信的前台响应。请在微信快捷键设置中确认「打开微信」为 Ctrl+Alt+W。","唤醒微信");
            }catch(InvalidOperationException ex){MessageBox.Show(this,ex.Message,"唤醒微信");}
            finally{wakingWeChat=false;}
        }

        async void ToggleBackgroundApps(Button anchor){
            if(backgroundPopup!=null){backgroundPopup.IsOpen=false;return;}
            if(previewWindow!=null)previewWindow.Close();
            var grid=new WrapPanel{MaxWidth=240};
            var loading=new TextBlock{Text="正在读取…",Foreground=TextColor,Margin=new Thickness(6)};
            grid.Children.Add(loading);
            var panel=new Popup{PlacementTarget=anchor,Placement=PlacementMode.Top,StaysOpen=false,AllowsTransparency=true,
                Child=new Border{Child=grid,Padding=new Thickness(8),CornerRadius=new CornerRadius(12),Background=CardColor,BorderBrush=Line,BorderThickness=new Thickness(1)}};
            backgroundPopup=panel;dockMenuOpen=true;
            panel.Closed+=(s,e)=>{if(backgroundPopup==panel){backgroundPopup=null;dockMenuOpen=false;}};
            grid.PreviewKeyDown+=(s,e)=>{if(e.Key==Key.Escape)panel.IsOpen=false;};
            panel.IsOpen=true;
            try{
                var pins=dockEntries.Where(entry=>entry.Pin!=null&&entry.Target!=null).SelectMany(entry=>entry.Target.Where(id=>id.StartsWith("path:",StringComparison.OrdinalIgnoreCase)).Select(id=>new {Path=id.Substring(5),Pin=entry.Pin})).ToList();
                var paths=await Task.Run(()=>BackgroundApps.Read(pins.Select(p=>p.Path).ToArray()));
                if(!panel.IsOpen)return;
                if(paths.Count==0){loading.Text="暂无后台应用";return;}
                grid.Children.Clear();
                foreach(var group in paths.GroupBy(BackgroundApps.DesktopExecutable,StringComparer.OrdinalIgnoreCase)){
                    var path=group.Key;
                    var owners=group.ToArray();
                    var exitPath=owners.FirstOrDefault(candidate=>string.Equals(candidate,path,StringComparison.OrdinalIgnoreCase))??owners[0];
                    var pin=pins.FirstOrDefault(p=>string.Equals(p.Path,path,StringComparison.OrdinalIgnoreCase));
                    var name=PathLabel(path,pin==null?null:pin.Pin.Name);
                    var button=Btn("",async ()=>{
                        panel.IsOpen=false;
                        if(string.Equals(path,Process.GetCurrentProcess().MainModule.FileName,StringComparison.OrdinalIgnoreCase)){
                            OpenDashboardFromDock();return;
                        }
                        if(ApplicationTray.Supports(path)&&ApplicationTray.Click(path,false))return;
                        if(RunningApps.IsWeChat(path)){
                            await WakeWeChat(path);
                            return;
                        }
                        if(ApplicationTray.ActivateAnyWindow(path))return;
                        try{
                            // Refresh on click: the dock monitor pauses while this popup is open.
                            var apps=await Task.Run(()=>RunningApps.Scan());
                            var window=apps.Where(app=>string.Equals(app.Path,path,StringComparison.OrdinalIgnoreCase))
                                .SelectMany(app=>app.Windows).FirstOrDefault(w=>RunningApps.CanActivate(w.Handle));
                            if(window!=null&&RunningApps.Activate(window.Handle,false))return;
                            if(pin!=null&&File.Exists(pin.Pin.Path)){Launch(pin.Pin.Path);return;}
                            var package=await Task.Run(()=>RunningApps.PackageLaunchId(path));
                            if(package!=null){StartShellTarget(new ProcessStartInfo("explorer.exe","shell:AppsFolder\\"+package){UseShellExecute=true});return;}
                            StartShellTarget(new ProcessStartInfo(path){UseShellExecute=true,WorkingDirectory=System.IO.Path.GetDirectoryName(path)});
                        }catch(Exception ex){MessageBox.Show(this,ex.Message,"打开后台应用");}
                    });

                    var actions=new ContextMenu();
                    Menu(actions,"打开",()=>button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
                    if(ApplicationTray.Supports(path)){
                        Menu(actions,"应用托盘菜单",()=>{
                            if(!ApplicationTray.Click(path,true))MessageBox.Show(this,"未能打开 "+name+" 的托盘菜单。","后台程序");
                        });
                    }
                    Menu(actions,exitPath==path?"退出应用":"退出后台组件",()=>{panel.IsOpen=false;RequestAppExit(exitPath,false);});
                    Menu(actions,"强制结束进程",()=>{panel.IsOpen=false;RequestAppExit(exitPath,true);});
                    Menu(actions,"打开文件所在位置",()=>{panel.IsOpen=false;if(File.Exists(path))Reveal(path);});
                    actions.Opened+=(s,e)=>panel.StaysOpen=true;
                    actions.Closed+=(s,e)=>{if(panel.IsOpen)panel.StaysOpen=false;};

                    if(ApplicationTray.Supports(path)){
                        button.PreviewMouseRightButtonUp+=(sender,args)=>{
                            args.Handled=true;
                            panel.IsOpen=false;
                            if(!ApplicationTray.Click(path,true)){
                                actions.IsOpen=true;
                            }
                        };
                        button.ContextMenuOpening+=(sender,args)=>args.Handled=true;
                    }else{
                        button.ContextMenu=actions;
                    }
                    button.Width=44;button.Height=44;button.Margin=new Thickness(2);button.Padding=new Thickness(4);button.ToolTip=name;
                    var icon=GetIcon(pin==null?path:pin.Pin.Path);
                    if(icon!=null)button.Content=new Image{Width=27,Height=27,Source=icon};
                    else button.Content=name.Substring(0,1);
                    System.Windows.Automation.AutomationProperties.SetName(button,name);grid.Children.Add(button);
                }
            }catch(Exception){if(panel.IsOpen){grid.Children.Clear();loading.Text="无法读取后台应用";grid.Children.Add(loading);}}
        }
        static string PathLabel(string path,string pinName){
            if(string.Equals(System.IO.Path.GetFileName(path),"AweSun.exe",StringComparison.OrdinalIgnoreCase))return "向日葵远程控制";
            return string.IsNullOrEmpty(pinName)?System.IO.Path.GetFileNameWithoutExtension(path):System.IO.Path.GetFileNameWithoutExtension(pinName);
        }
    }
}
