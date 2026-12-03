using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace WinBoard {
    internal static class AppExitRequest {
        [StructLayout(LayoutKind.Sequential)]
        struct Instance { public int Pid; public uint StartLow,StartHigh; }
        [DllImport("rstrtmgr.dll",CharSet=CharSet.Unicode)] static extern int RmStartSession(out uint session,uint flags,StringBuilder key);
        [DllImport("rstrtmgr.dll")] static extern int RmRegisterResources(uint session,uint files,IntPtr names,uint count,[In] Instance[] apps,uint services,IntPtr serviceNames);
        [DllImport("rstrtmgr.dll")] static extern int RmShutdown(uint session,uint flags,IntPtr callback);
        [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint session);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window,uint message,IntPtr wp,IntPtr lp);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback,IntPtr lParam);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
        delegate bool EnumWindowsProc(IntPtr hWnd,IntPtr lParam);

        static bool RequestAllWindowsClose(HashSet<uint> pids){
            bool sent=false;
            EnumWindows((w,lParam)=>{
                uint pid;
                GetWindowThreadProcessId(w,out pid);
                if(pids.Contains(pid)){
                    PostMessage(w,0x0010,IntPtr.Zero,IntPtr.Zero); // WM_CLOSE
                    PostMessage(w,0x0012,IntPtr.Zero,IntPtr.Zero); // WM_QUIT
                    sent=true;
                }
                return true;
            },IntPtr.Zero);
            return sent;
        }

        internal static void Request(string executable, bool force = false){
            var apps=new List<Instance>();
            var pids=new HashSet<uint>();
            string targetFolder=Path.GetDirectoryName(executable);
            using(var self=Process.GetCurrentProcess()){
                foreach(var p in Process.GetProcesses())using(p){
                    try{
                        if(p.Id==self.Id||p.SessionId!=self.SessionId)continue;
                        string procPath=RunningApps.ProcessPath((uint)p.Id);
                        if(string.IsNullOrEmpty(procPath))continue;
                        bool match=string.Equals(procPath,executable,StringComparison.OrdinalIgnoreCase);
                        if(!match&&!string.IsNullOrEmpty(targetFolder)&&
                            procPath.StartsWith(targetFolder,StringComparison.OrdinalIgnoreCase)&&
                            string.Equals(p.ProcessName,Path.GetFileNameWithoutExtension(executable),StringComparison.OrdinalIgnoreCase)){
                            match=true;
                        }
                        if(match){
                            long start=p.StartTime.ToFileTimeUtc();
                            apps.Add(new Instance{Pid=p.Id,StartLow=(uint)start,StartHigh=(uint)(start>>32)});
                            pids.Add((uint)p.Id);
                        }
                    }catch(InvalidOperationException){}catch(Win32Exception){}
                }
            }
            if(apps.Count==0)return;

            if(!force){
                // 1. Post WM_CLOSE and WM_QUIT to all windows of the processes.
                RequestAllWindowsClose(pids);

                // 2. Try Restart Manager shutdown for supported apps.
                try{
                    uint session;
                    if(RmStartSession(out session,0,new StringBuilder(33))==0){
                        try{
                            if(RmRegisterResources(session,0,IntPtr.Zero,(uint)apps.Count,apps.ToArray(),0,IntPtr.Zero)==0){
                                RmShutdown(session,0,IntPtr.Zero);
                            }
                        }finally{RmEndSession(session);}
                    }
                }catch{}

                // Wait up to 1000ms for graceful shutdown.
                var deadline=Stopwatch.StartNew();
                while(IsRunning(executable)&&deadline.ElapsedMilliseconds<1000)System.Threading.Thread.Sleep(100);
            }

            // If still running (or forced), terminate the processes so background tray apps
            // that ignore WM_CLOSE actually close as requested.
            if(IsRunning(executable)){
                foreach(uint pid in pids){
                    try{
                        using(var proc=Process.GetProcessById((int)pid)){
                            if(!proc.HasExited){
                                proc.Kill();
                                proc.WaitForExit(800);
                            }
                        }
                    }catch{}
                }
            }
        }
        static bool IsRunning(string executable){
            using(var self=Process.GetCurrentProcess()){
                foreach(var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))using(p){
                    try{if(p.SessionId==self.SessionId&&string.Equals(RunningApps.ProcessPath((uint)p.Id),executable,StringComparison.OrdinalIgnoreCase))return true;}
                    catch(InvalidOperationException){}
                }
            }
            return false;
        }
    }

    internal static class WindowsRecentFiles {
        [ComImport,Guid("3C594F9F-9F30-47A1-979A-C9E83D3D0A06"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDocumentLists {
            void SetAppID([MarshalAs(UnmanagedType.LPWStr)]string appId);
            void GetList(int kind,uint count,ref Guid iid,[MarshalAs(UnmanagedType.Interface)]out IObjects objects);
        }
        [ComImport,Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IObjects {
            void GetCount(out uint count);
            void GetAt(uint index,ref Guid iid,[MarshalAs(UnmanagedType.IUnknown)]out object item);
        }
        [DllImport("shell32.dll")] static extern int SHGetIDListFromObject([MarshalAs(UnmanagedType.IUnknown)]object item,out IntPtr pidl);
        [DllImport("shell32.dll")] static extern int SHGetNameFromIDList(IntPtr pidl,uint flags,out IntPtr value);
        static void Release(object o){if(o!=null&&Marshal.IsComObject(o))Marshal.ReleaseComObject(o);}
        static string ReadAppId(string path){
            object shell=null,folder=null,item=null;
            try{
                shell=Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                var method=System.Reflection.BindingFlags.InvokeMethod;
                folder=shell.GetType().InvokeMember("NameSpace",method,null,shell,new object[]{Path.GetDirectoryName(path)});
                if(folder==null)return null;
                item=folder.GetType().InvokeMember("ParseName",method,null,folder,new object[]{Path.GetFileName(path)});
                return item==null?null:Convert.ToString(item.GetType().InvokeMember("ExtendedProperty",method,null,item,new object[]{"System.AppUserModel.ID"}));
            }finally{Release(item);Release(folder);Release(shell);}
        }
        public static List<string> Read(string launch){
            var paths=new List<string>();IDocumentLists lists=null;IObjects objects=null;
            try{
                string id=ReadAppId(launch);
                if(string.IsNullOrWhiteSpace(id))return paths;
                lists=(IDocumentLists)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("86BEC222-30F2-47E0-9F25-60D11CD75C28")));
                lists.SetAppID(id);
                var arrayId=typeof(IObjects).GUID;lists.GetList(0,12,ref arrayId,out objects);
                uint count;objects.GetCount(out count);
                var itemId=new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
                for(uint i=0;i<Math.Min(count,12u);i++){
                    object item=null;IntPtr pidl=IntPtr.Zero,name=IntPtr.Zero;
                    try{
                        objects.GetAt(i,ref itemId,out item);
                        if(SHGetIDListFromObject(item,out pidl)==0&&SHGetNameFromIDList(pidl,0x80058000,out name)==0)paths.Add(Marshal.PtrToStringUni(name));
                    }catch(COMException){}finally{Marshal.FreeCoTaskMem(name);Marshal.FreeCoTaskMem(pidl);Release(item);}
                }
            }catch(COMException){}catch(System.Reflection.TargetInvocationException){}finally{Release(objects);Release(lists);}
            return paths;
        }
    }

    public partial class Board {
        async void RequestAppExit(string path, bool force = false){
            using(var self=Process.GetCurrentProcess()){
                if(string.Equals(path,self.MainModule.FileName,StringComparison.OrdinalIgnoreCase)){(dashboardHost??this).Quit();return;}
            }
            try{await Task.Run(()=>AppExitRequest.Request(path, force));}
            catch(Exception ex){MessageBox.Show(this,"应用退出失败："+ex.Message,"退出应用");}
        }
        static string DockExecutable(DockEntry entry){
            string path=entry.App==null?null:entry.App.Path;
            if(path!=null&&path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))return path;
            var id=entry.Target==null?null:entry.Target.FirstOrDefault(x=>x.StartsWith("path:",StringComparison.OrdinalIgnoreCase)&&x.EndsWith(".exe",StringComparison.OrdinalIgnoreCase));
            return id==null?null:id.Substring(5);
        }
        void OpenAppFiles(string launch,string key,string[] paths){
            var info=new ProcessStartInfo(launch,string.Join(" ",paths.Select(QuoteDropPath))){UseShellExecute=true};
            StartShellTarget(info);
            if(prefs.RecentAppFiles==null)prefs.RecentAppFiles=new Dictionary<string,List<string>>();
            key=key.ToLowerInvariant();
            List<string> older;
            prefs.RecentAppFiles.TryGetValue(key,out older);
            prefs.RecentAppFiles[key]=paths.Concat(older??new List<string>()).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList();
            Save();
        }
        void AddRecentAppFiles(ContextMenu menu,string launch,string key){
            var recent=new MenuItem{Header="最近打开"};
            menu.Items.Add(recent);
            recent.Items.Add(new MenuItem{Header="正在读取…",IsEnabled=false});
            bool loaded=false;
            recent.SubmenuOpened+=async(s,e)=>{
                if(loaded)return;loaded=true;
                List<string> saved=null;
                if(prefs.RecentAppFiles!=null)prefs.RecentAppFiles.TryGetValue(key.ToLowerInvariant(),out saved);
                var system=await Task.Run(()=>WindowsRecentFiles.Read(launch));
                recent.Items.Clear();
                foreach(string path in (saved??new List<string>()).Concat(system).Distinct(StringComparer.OrdinalIgnoreCase).Where(x=>File.Exists(x)||Directory.Exists(x)).Take(12)){
                    var item=new MenuItem{Header=System.IO.Path.GetFileName(path),ToolTip=path};
                    item.Click+=(sender,args)=>{try{OpenAppFiles(launch,key,new[]{path});}catch(Exception ex){MessageBox.Show(this,ex.Message,"打开最近项目");}};
                    recent.Items.Add(item);
                }
                if(recent.Items.Count==0)recent.Items.Add(new MenuItem{Header="暂无最近项目",IsEnabled=false});
            };
        }
    }
}
