using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace WinBoard {
    public partial class Board {
        [DataContract] sealed class DeviceBattery {
            [DataMember] public string Name {get;set;}
            [DataMember] public int? Percent {get;set;}
            [DataMember] public string Connection {get;set;}
        }
        static async Task<DeviceBattery[]> ReadDeviceBatteries(){
            string script;
            using(var resource=typeof(Board).Assembly.GetManifestResourceStream("WinBoard.DeviceBattery.ps1"))
            using(var reader=new StreamReader(resource))script=reader.ReadToEnd();
            var info=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoProfile -NonInteractive -EncodedCommand "+Convert.ToBase64String(Encoding.Unicode.GetBytes(script))){
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,StandardOutputEncoding=Encoding.UTF8
            };
            using(var process=Process.Start(info)){
                var output=process.StandardOutput.ReadToEndAsync();
                if(!await Task.Run(()=>process.WaitForExit(60000))){
                    try{process.Kill();}catch(InvalidOperationException){}
                    throw new TimeoutException("蓝牙查询超时");
                }
                if(process.ExitCode!=0)throw new IOException("Windows 蓝牙查询失败");
                using(var data=new MemoryStream(Encoding.UTF8.GetBytes(await output)))
                    return (DeviceBattery[])new DataContractJsonSerializer(typeof(DeviceBattery[])).ReadObject(data);
            }
        }
        void BuildDeviceBattery(Window window,ContentControl host){
            var layout=new DockPanel();
            var header=new DockPanel{LastChildFill=false,Margin=new Thickness(0,0,0,10)};
            var status=WText("正在读取…",11,"#D3CADA");
            var list=new StackPanel();
            bool busy=false;
            Action refresh=async ()=>{
                if(busy||!window.IsVisible)return;
                busy=true;
                try{
                    var rows=await ReadDeviceBatteries();
                    if(!window.IsVisible)return;
                    list.Children.Clear();
                    foreach(var item in rows){
                        var row=new DockPanel{Margin=new Thickness(0,0,0,10)};
                        var level=WText(item.Percent.HasValue?item.Percent.Value+"%":"暂无电量",14);
                        level.Margin=new Thickness(10,0,0,0);
                        DockPanel.SetDock(level,Dock.Right);row.Children.Add(level);
                        var details=new StackPanel();
                        var name=WText(item.Name,14);
                        name.TextWrapping=TextWrapping.NoWrap;
                        name.TextTrimming=TextTrimming.CharacterEllipsis;
                        var openSettings=Btn("",()=>Launch("ms-settings:bluetooth"));
                        openSettings.Tag="widget-device-name";
                        openSettings.Content=name;
                        openSettings.Background=Brushes.Transparent;
                        openSettings.BorderThickness=new Thickness(0);
                        openSettings.Padding=new Thickness(0);
                        openSettings.Margin=new Thickness(0);
                        openSettings.HorizontalAlignment=HorizontalAlignment.Left;
                        openSettings.ToolTip=item.Name+" · 打开蓝牙设置";
                        System.Windows.Automation.AutomationProperties.SetName(openSettings,item.Name);
                        var connection=WText(item.Connection+" · 已连接",11);
                        var foreground=WidgetFontBrush(AppearanceFor("devices"));
                        name.Foreground=foreground;level.Foreground=foreground;connection.Foreground=foreground;
                        details.Children.Add(openSettings);details.Children.Add(connection);
                        row.Children.Add(details);list.Children.Add(row);
                    }
                    status.Text=rows.Length==0?"未检测到受支持的设备":"";
                    status.Visibility=rows.Length==0?Visibility.Visible:Visibility.Collapsed;
                }catch(Exception){
                    if(window.IsVisible){status.Text="读取失败 · 可点击刷新重试";status.Visibility=Visibility.Visible;}
                }finally{busy=false;}
            };
            var button=WidgetAction("refresh","刷新设备",refresh);
            var glyph=(System.Windows.Shapes.Path)button.Content;
            glyph.Stroke=Brushes.Black;
            glyph.StrokeThickness=2;
            button.Opacity=1;
            button.MouseLeave+=(s,e)=>button.Opacity=1;
            DockPanel.SetDock(button,Dock.Right);header.Children.Add(button);
            DockPanel.SetDock(header,Dock.Top);layout.Children.Add(header);
            DockPanel.SetDock(status,Dock.Bottom);layout.Children.Add(status);
            layout.Children.Add(new ScrollViewer{Content=list,VerticalScrollBarVisibility=ScrollBarVisibility.Hidden});
            host.Content=layout;
            var timer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(30)};
            timer.Tick+=(s,e)=>refresh();
            window.IsVisibleChanged+=(s,e)=>{if(window.IsVisible){timer.Start();refresh();}else timer.Stop();};
            window.Closed+=(s,e)=>timer.Stop();
        }
    }
}
