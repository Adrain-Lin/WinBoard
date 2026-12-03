using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace WinBoard {
    public partial class Board {
        Board dashboardHost,dockHost;
        delegate IntPtr DesktopMouseCallback(int code,IntPtr message,IntPtr data);
        DesktopMouseCallback desktopMouseCallback;
        IntPtr desktopMouseHook;
        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookExW(int kind,DesktopMouseCallback callback,IntPtr module,uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook,int code,IntPtr message,IntPtr data);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPhysicalPoint(DockPoint point);
        [DllImport("user32.dll",EntryPoint="GetAncestor")] static extern IntPtr DesktopHitRoot(IntPtr window,uint flags);
        [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassNameW(IntPtr window,StringBuilder name,int size);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out uint pid);
        [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr window);

        static bool HitDesktop(IntPtr eventData){
            var point=(DockPoint)Marshal.PtrToStructure(eventData,typeof(DockPoint));
            var rootWindow=DesktopHitRoot(WindowFromPhysicalPoint(point),2);
            var shell=GetShellWindow();
            if(rootWindow==IntPtr.Zero||shell==IntPtr.Zero)return false;
            if(rootWindow==shell)return true;
            uint owner,shellOwner;
            GetWindowThreadProcessId(rootWindow,out owner);
            GetWindowThreadProcessId(shell,out shellOwner);
            if(owner!=shellOwner)return false;
            var name=new StringBuilder(64);
            GetClassNameW(rootWindow,name,name.Capacity);
            return name.ToString()=="WorkerW"||name.ToString()=="Progman";
        }
        Action updateDesktopWatch;
        System.Windows.Threading.DispatcherTimer startWatch;
        DateTime startOpenDeadline;
        bool sawStartPanel;
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]
        static extern IntPtr FindWindowExW(IntPtr parent,IntPtr previous,string cls,string title);

        static IntPtr VisibleStartPanel(){
            IntPtr window=IntPtr.Zero;
            while((window=FindWindowExW(IntPtr.Zero,window,"Windows.UI.Core.CoreWindow",null))!=IntPtr.Zero){
                if(!RunningApps.CanActivate(window))continue;
                uint pid;GetWindowThreadProcessId(window,out pid);
                string exe=System.IO.Path.GetFileName(RunningApps.ProcessPath(pid));
                if(string.Equals(exe,"StartMenuExperienceHost.exe",StringComparison.OrdinalIgnoreCase)||
                   string.Equals(exe,"SearchHost.exe",StringComparison.OrdinalIgnoreCase)||
                   string.Equals(exe,"SearchApp.exe",StringComparison.OrdinalIgnoreCase))return window;
            }
            return IntPtr.Zero;
        }
        void ToggleSystemStart(){
            if(dashboardHost!=null){dashboardHost.ToggleSystemStart();return;}
            if(startWatch==null){
                startWatch=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(160)};
                startWatch.Tick+=(s,e)=>{
                    if(VisibleStartPanel()!=IntPtr.Zero)sawStartPanel=true;
                    else if(sawStartPanel||DateTime.UtcNow>=startOpenDeadline){
                        startWatch.Stop();updateDesktopWatch();
                    }
                };
            }
            sawStartPanel=false;startOpenDeadline=DateTime.UtcNow.AddSeconds(2);
            startWatch.Start();updateDesktopWatch();
            System.Windows.Forms.SendKeys.SendWait("^{ESC}");
        }
        void DismissStartOnDesktop(){
            if(startWatch==null||!startWatch.IsEnabled)return;
            IntPtr panel=VisibleStartPanel();
            if(panel==IntPtr.Zero)return;
            // Address only the visible shell flyout. The desktop receives the original click.
            PostMessage(panel,0x100,new IntPtr(27),new IntPtr(0x00010001));
            PostMessage(panel,0x101,new IntPtr(27),new IntPtr(unchecked((int)0xC0010001)));
        }
        void WatchDesktopClicks(){
            var hwnd=new WindowInteropHelper(this).Handle;
            desktopMouseCallback=(code,msg,data)=>{
                if(code>=0&&msg.ToInt64()==0x0201&&!quitting&&HitDesktop(data)){
                    Dispatcher.BeginInvoke(new Action(()=>{
                        if(quitting)return;
                        DismissStartOnDesktop();
                        if(IsVisible&&IsWindowEnabled(hwnd))EnterCompact();
                    }));
                }
                return CallNextHookEx(IntPtr.Zero,code,msg,data);
            };
            Action stop=()=>{
                if(desktopMouseHook==IntPtr.Zero)return;
                UnhookWindowsHookEx(desktopMouseHook);desktopMouseHook=IntPtr.Zero;
            };
            updateDesktopWatch=()=>{
                if(quitting||(!IsVisible&&(startWatch==null||!startWatch.IsEnabled))){stop();return;}
                if(desktopMouseHook==IntPtr.Zero)
                    desktopMouseHook=SetWindowsHookExW(14,desktopMouseCallback,GetModuleHandle(null),0);
            };
            IsVisibleChanged+=(s,e)=>updateDesktopWatch();
            Closed+=(s,e)=>{if(startWatch!=null)startWatch.Stop();stop();};
            updateDesktopWatch();
        }

        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window,IntPtr after,int x,int y,int width,int height,uint flags);
        // The Dock shares the live model with the dashboard, but owns its own visual tree,
        // running-app monitor and visibility timer. Widgets, tray and shutdown belong to the dashboard.
        Board(Board dashboard) {
            dashboardHost=dashboard;prefs=dashboard.prefs;compact=true;
            Title="WinBoard · 紧凑栏";Icon=AppBrand.Image;FontFamily=dashboard.FontFamily;FontSize=13;
            WindowStyle=WindowStyle.None;ResizeMode=ResizeMode.NoResize;AllowsTransparency=prefs.DockStyle==2||prefs.CompactAppearance.Opacity<=0;Background=Brushes.Transparent;
            ShowInTaskbar=false;ShowActivated=false;MinWidth=210;MinHeight=78;Height=78;
            Left=prefs.DockX??SystemParameters.WorkArea.Left;Top=prefs.DockY??SystemParameters.WorkArea.Top;
            Build();var area=SystemParameters.WorkArea;
            Left=prefs.DockX.HasValue?Math.Max(area.Left,Math.Min(prefs.DockX.Value,area.Right-Width)):area.Left+(area.Width-Width)/2;
            Top=prefs.DockY.HasValue?Math.Max(area.Top,Math.Min(prefs.DockY.Value-dockTopPadding,area.Bottom-Height)):area.Bottom-Height-12;
            Loaded+=(s,e)=>{RememberDockPosition();Save();};
            EventHandler onDisplayChanged=(s,e)=>{
                Dispatcher.BeginInvoke(new Action(()=>{
                    if(quitting||!compact)return;
                    EnsureDockOnScreen();
                    if(!dockAutoHidden&&!dockAutoAnimating&&IsVisible)RememberDockRevealArea();
                }));
            };
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged+=onDisplayChanged;
            Closed+=(s,e)=>{Microsoft.Win32.SystemEvents.DisplaySettingsChanged-=onDisplayChanged;};
            PreviewMouseLeftButtonDown+=(s,e)=>{if((Keyboard.Modifiers&ModifierKeys.Alt)!=0){e.Handled=true;if(prefs.DockPositionLocked)return;try{DragMove();RememberDockPosition();Save();}catch(InvalidOperationException){}}};
            Closing+=(s,e)=>{if(!quitting){e.Cancel=true;dashboardHost.EnterCompact();}};
            StateChanged+=(s,e)=>{if(!quitting&&WindowState!=WindowState.Normal)WindowState=WindowState.Normal;};
            KeyDown+=(s,e)=>{
                if(e.Key==Key.Escape){RestoreDashboard();e.Handled=true;}
                if(Keyboard.Modifiers==ModifierKeys.Control&&e.Key==Key.N){RestoreDashboard();dashboardHost.EditProject(null);e.Handled=true;}
                if(Keyboard.Modifiers==ModifierKeys.Control&&e.Key==Key.F){RestoreDashboard();dashboardHost.search.Focus();e.Handled=true;}
            };
        }
        void EnsureDockWindow() {
            if(dashboardHost!=null){dashboardHost.EnsureDockWindow();return;}
            if(quitting)return;
            if(dockHost==null)dockHost=new Board(this);
            dockHost.EnsureDockOnScreen();
            dockHost.RevealAutoHiddenDock();if(!dockHost.IsVisible)dockHost.Show();
            if(!dockHost.Topmost)SetWindowPos(new WindowInteropHelper(dockHost).Handle,IntPtr.Zero,0,0,0,0,0x13);
        }
        void CloseDockWindow() {
            if(dockHost==null)return;var dock=dockHost;dockHost=null;
            if(dock.backgroundPopup!=null)dock.backgroundPopup.IsOpen=false;
            dock.quitting=true;dock.ResetDockAutoHide();
            if(dock.dockHideTimer!=null)dock.dockHideTimer.Stop();
            if(dock.runningTimer!=null)dock.runningTimer.Stop();
            dock.RememberDockPosition();dock.Close();
        }
        void RefreshDockPreferences() {
            var host=dashboardHost??this;var dock=host.dockHost;if(dock==null)return;
            if(dock.AllowsTransparency!=(prefs.DockStyle==2||prefs.CompactAppearance.Opacity<=0)) {
                var entries=dock.dockEntries.ToArray();var apps=dock.runningApps;double scroll=dock.dockScrollOffset;var foreground=dock.dockForeground;
                host.CloseDockWindow();host.EnsureDockWindow();dock=host.dockHost;
                dock.dockEntries.Clear();dock.dockEntries.AddRange(entries);dock.runningApps=apps;dock.dockScrollOffset=scroll;dock.dockForeground=foreground;dock.Build();return;
            }
            if(!prefs.AutoHideDock&&!prefs.HideDockForAnyApp){dock.ResetDockAutoHide();dock.Show();}
            dock.Build();
        }
    }
}
