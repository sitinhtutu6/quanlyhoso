using DmsShared.Models;
using DmsWebServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
// Thay thế MySql bằng SqlClient của Microsoft
using MySqlConnector;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Navigation;
// FIX XUNG ĐỘT MÀU SẮC GIỮA WPF VÀ WINFORMS
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;

namespace DmsControlPanel
{
    public partial class MainWindow : Window
    {
        private WebApplication? _webApp;
        private CancellationTokenSource? _cts;
        private System.Windows.Forms.NotifyIcon? _trayIcon;

        // Cấu hình mạng LAN cho tính năng Tìm Server
        private const int DISCOVERY_PORT = 9999;
        private const string REQUEST_MSG = "WHERE_ARE_YOU";
        private const string RESPONSE_MSG = "I_AM_SERVER";

        public MainWindow()
        {
            InitializeComponent();
            SetupSystemTray();
            LoadConfig();

            // Tự động bật Web nếu cấu hình cho phép
            if (ChkAutoStartWeb.IsChecked == true)
            {
                Task.Delay(1000).ContinueWith(_ => Dispatcher.Invoke(() => BtnStart_Click(null, null)));
            }
        }


        // ==========================================
        // 1. TÍNH NĂNG TEST KẾT NỐI DATABASE (MYSQL)
        // ==========================================
        private async void BtnTestDb_Click(object sender, RoutedEventArgs e)
        {
            // Cú pháp chuẩn của MySQL
            string testConn = $"Server={TxtMySqlHost.Text};Uid={TxtMySqlUser.Text};Pwd={TxtMySqlPass.Password};Connection Timeout=3;";
            try
            {
                BtnTestDb.IsEnabled = false; BtnTestDb.Content = "...";
                WriteLog("🔍 Đang kết nối MySQL...", Brushes.Yellow);

                using var conn = new MySqlConnection(testConn);
                await conn.OpenAsync();

                using var cmd = new MySqlCommand("SHOW DATABASES;", conn);
                using var reader = await cmd.ExecuteReaderAsync();

                var dbs = new List<string>();
                while (await reader.ReadAsync()) dbs.Add(reader.GetString(0));

                var cleanDbs = dbs.Where(d => d != "information_schema" && d != "mysql" && d != "performance_schema" && d != "sys").ToList();
                CboDbName.ItemsSource = cleanDbs;
                CboDbName.IsDropDownOpen = true;

                WriteLog($"✅ Thành công. Tìm thấy {cleanDbs.Count} Database.", Brushes.LimeGreen);
                System.Windows.MessageBox.Show($"Kết nối MySQL tốt!\nTìm thấy {cleanDbs.Count} Database.", "Thành công", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                WriteLog($"❌ Lỗi kết nối MySQL: {ex.Message}", Brushes.Red);
            }
            finally
            {
                BtnTestDb.IsEnabled = true; BtnTestDb.Content = "🔍 KIỂM TRA DB";
            }
        }

        // ==========================================
        // 2. KHỞI CHẠY WEB SERVER & ĐỒNG BỘ DATABASE
        // ==========================================
        private async void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            if (_webApp != null) return;
            BtnStart.IsEnabled = false;

            // Chuỗi kết nối đẩy sang WebStartup
            string currentDbConn = $"Server={TxtMySqlHost.Text};Database={CboDbName.Text};Uid={TxtMySqlUser.Text};Pwd={TxtMySqlPass.Password};";

            try
            {
                if (int.TryParse(TxtPort.Text, out int port)) OpenFirewallPort(port);
                WriteLog("🌍 Đang dựng Web Server...", Brushes.LightBlue);

                string baseDir = AppContext.BaseDirectory;
                Directory.SetCurrentDirectory(baseDir);
                string wwwrootPath = Path.Combine(baseDir, "wwwroot");
                if (!Directory.Exists(wwwrootPath)) Directory.CreateDirectory(wwwrootPath);

                var options = new WebApplicationOptions { ContentRootPath = baseDir, WebRootPath = wwwrootPath };
                var builder = WebApplication.CreateBuilder(options);
                builder.WebHost.UseUrls($"http://0.0.0.0:{TxtPort.Text}");

                // Bơm chuỗi kết nối MySQL vào
                WebStartup.ConfigureServices(builder, currentDbConn);
                builder.Services.AddHostedService<ServerDiscoveryService>();

                _webApp = builder.Build();

                WriteLog("⏳ Đang đồng bộ Database và Tài khoản...", Brushes.Yellow);
                await WebStartup.InitializeDatabaseAsync(_webApp);
                WebStartup.ConfigurePipeline(_webApp);

                _cts = new CancellationTokenSource();
                await _webApp.StartAsync(_cts.Token);

                SaveConfig();

                TxtStatus.Text = "RUNNING"; TxtStatus.Foreground = Brushes.LimeGreen;
                BtnStop.IsEnabled = true;
                WriteLog($"✅ Thành công! Web chạy tại: http://localhost:{TxtPort.Text}", Brushes.LimeGreen);
            }
            catch (Exception ex)
            {
                WriteLog($"❌ Lỗi Start: {ex.Message}", Brushes.Red);
                if (_webApp != null)
                {
                    await _webApp.DisposeAsync();
                    _webApp = null;
                }
                BtnStart.IsEnabled = true;
            }
        }

        private async void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            if (_webApp != null)
            {
                await _webApp.StopAsync();
                await _webApp.DisposeAsync();
                _webApp = null;
                WriteLog("🛑 Web Server đã dừng.", Brushes.Orange);
            }
            TxtStatus.Text = "STOPPED"; TxtStatus.Foreground = Brushes.Red;
            BtnStart.IsEnabled = true; BtnStop.IsEnabled = false;
        }

        // ==========================================
        // 3. TÌM SERVER LAN & MỞ TƯỜNG LỬA
        // ==========================================
        private async void BtnFindWeb_Click(object sender, RoutedEventArgs e)
        {
            WriteLog("📡 Đang quét mạng LAN tìm Web...", Brushes.Yellow);
            using var udpClient = new UdpClient { EnableBroadcast = true };
            udpClient.Client.ReceiveTimeout = 2000;
            try
            {
                var req = Encoding.UTF8.GetBytes(REQUEST_MSG);
                await udpClient.SendAsync(req, req.Length, new IPEndPoint(IPAddress.Broadcast, DISCOVERY_PORT));

                var start = DateTime.Now;
                while ((DateTime.Now - start).TotalMilliseconds < 2000)
                {
                    if (udpClient.Available > 0)
                    {
                        var res = await udpClient.ReceiveAsync();
                        if (Encoding.UTF8.GetString(res.Buffer) == RESPONSE_MSG)
                        {
                            WriteLog($"✅ Đã tìm thấy Server tại IP: {res.RemoteEndPoint.Address}", Brushes.LimeGreen);
                            Process.Start(new ProcessStartInfo($"http://{res.RemoteEndPoint.Address}:{TxtPort.Text}") { UseShellExecute = true });
                            return;
                        }
                    }
                    await Task.Delay(50);
                }
                WriteLog("❌ Không tìm thấy Server nào trong mạng.", Brushes.Red);
            }
            catch { }
        }

        private void OpenFirewallPort(int port)
        {
            try
            {
                var principal = new WindowsPrincipal(WindowsIdentity.GetCurrent());
                if (principal.IsInRole(WindowsBuiltInRole.Administrator))
                {
                    string ruleName = $"DmsApp_Port_{port}";
                    Process.Start(new ProcessStartInfo("netsh", $"advfirewall firewall delete rule name=\"{ruleName}\" protocol=TCP localport={port}") { CreateNoWindow = true, UseShellExecute = false })?.WaitForExit();
                    Process.Start(new ProcessStartInfo("netsh", $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow protocol=TCP localport={port}") { CreateNoWindow = true, UseShellExecute = false })?.WaitForExit();
                    WriteLog($"🔓 Đã mở Port {port} qua Windows Firewall.", Brushes.LimeGreen);
                }
                else WriteLog("⚠️ Chưa chạy quyền Admin. Có thể máy khác trong mạng LAN sẽ không truy cập được.", Brushes.Orange);
            }
            catch { }
        }

        // ==========================================
        // 4. LƯU/ĐỌC CẤU HÌNH & KHỞI ĐỘNG CÙNG WIN
        // ==========================================
        private void BtnSaveConfig_Click(object sender, RoutedEventArgs e)
        {
            SaveConfig();
            System.Windows.MessageBox.Show("Đã lưu cấu hình thành công!", "Thông báo", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void SaveConfig()
        {
            try
            {
                var json = new JsonObject
                {
                    ["Port"] = TxtPort.Text,
                    ["DbName"] = CboDbName.Text,
                    ["Host"] = TxtMySqlHost.Text,
                    ["User"] = TxtMySqlUser.Text,
                    ["Password"] = TxtMySqlPass.Password, // 🔥 THÊM DÒNG NÀY
                    ["AutoWeb"] = ChkAutoStartWeb.IsChecked
                };
                File.WriteAllText("settings.json", json.ToString());
            }
            catch { }
        }

        private void LoadConfig()
        {
            if (File.Exists("settings.json"))
            {
                try
                {
                    var node = JsonNode.Parse(File.ReadAllText("settings.json"));
                    TxtPort.Text = node?["Port"]?.ToString() ?? "7078";
                    CboDbName.Text = node?["DbName"]?.ToString() ?? "dms_production";
                    TxtMySqlHost.Text = node?["Host"]?.ToString() ?? "localhost\\SQLEXPRESS";
                    TxtMySqlUser.Text = node?["User"]?.ToString() ?? "sa";
                    TxtMySqlPass.Password = node?["Password"]?.ToString() ?? ""; // 🔥 THÊM DÒNG NÀY

                    if (bool.TryParse(node?["AutoWeb"]?.ToString(), out bool web)) ChkAutoStartWeb.IsChecked = web;
                }
                catch { }
            }
            var rk = Registry.CurrentUser.OpenSubKey("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run", false);
            if (rk?.GetValue("DmsAppServer") != null) ChkStartWithWin.IsChecked = true;
        }

        private void ChkStartWithWin_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var rk = Registry.CurrentUser.OpenSubKey("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run", true);
                if (ChkStartWithWin.IsChecked == true)
                    rk?.SetValue("DmsAppServer", Process.GetCurrentProcess().MainModule?.FileName ?? "");
                else
                    rk?.DeleteValue("DmsAppServer", false);
            }
            catch { }
        }

        // ==========================================
        // 5. SYSTEM TRAY & TIỆN ÍCH HIỂN THỊ
        // ==========================================
        private void SetupSystemTray()
        {
            _trayIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = System.Drawing.SystemIcons.Application,
                Text = "DMS Server",
                Visible = true
            };
            _trayIcon.DoubleClick += (s, e) => { Show(); WindowState = WindowState.Normal; Activate(); };

            var menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add("Mở Bảng Điều Khiển", null, (s, e) => { Show(); WindowState = WindowState.Normal; Activate(); });
            menu.Items.Add("Thoát Hoàn Toàn", null, (s, e) => ExitApp());
            _trayIcon.ContextMenuStrip = menu;
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            e.Cancel = true;
            Hide();
            _trayIcon?.ShowBalloonTip(2000, "DMS Server", "Hệ thống vẫn đang chạy nền.", System.Windows.Forms.ToolTipIcon.Info);
        }

        private async void ExitApp()
        {
            if (_trayIcon != null) _trayIcon.Visible = false;
            if (_webApp != null) await _webApp.StopAsync();
            System.Windows.Application.Current.Shutdown();
        }

        private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            e.Handled = true;
        }

        private void WriteLog(string msg, Brush color)
        {
            Dispatcher.Invoke(() => {
                LogParagraph.Inlines.Add(new Run($"[{DateTime.Now:HH:mm:ss}] {msg}\n") { Foreground = color });
                RtbLogs.ScrollToEnd();
            });
        }
    }

    // ==========================================
    // 6. DỊCH VỤ BACKGROUND LẮNG NGHE MẠNG LAN
    // ==========================================
    public class ServerDiscoveryService : Microsoft.Extensions.Hosting.BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var udpServer = new UdpClient(9999) { EnableBroadcast = true };
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var res = await udpServer.ReceiveAsync(stoppingToken);
                    if (Encoding.UTF8.GetString(res.Buffer) == "WHERE_ARE_YOU")
                    {
                        var data = Encoding.UTF8.GetBytes("I_AM_SERVER");
                        await udpServer.SendAsync(data, data.Length, res.RemoteEndPoint);
                    }
                }
                catch { }
            }
        }
    }
}