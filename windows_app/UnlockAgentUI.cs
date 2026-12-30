#if !SERVICE_HOST
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PCControllerApp
{
    internal static class ServiceAgentBridge
    {
        private static volatile bool _running = false;
        private static Thread _thread;

        public static void Start()
        {
            if (_running) return;
            _running = true;
            _thread = new Thread(ListenLoop);
            _thread.IsBackground = true;
            _thread.Name = "ServiceAgentBridge";
            _thread.Start();
        }

        public static void Stop()
        {
            _running = false;
        }

        public static Dictionary<string, object> SendCommand(Dictionary<string, object> payload, int timeoutMs = 4000)
        {
            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                using (NamedPipeClientStream cli = new NamedPipeClientStream(".", MachinePaths.ServiceIpcPipeName, PipeDirection.InOut))
                {
                    cli.Connect(timeoutMs);
                    using (StreamWriter sw = new StreamWriter(cli, Encoding.UTF8) { AutoFlush = true })
                    using (StreamReader sr = new StreamReader(cli, Encoding.UTF8))
                    {
                        sw.WriteLine(ser.Serialize(payload));
                        string line = sr.ReadLine();
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            return ser.Deserialize<Dictionary<string, object>>(line);
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static void ListenLoop()
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            while (_running)
            {
                try
                {
                    using (NamedPipeClientStream cli = new NamedPipeClientStream(".", MachinePaths.ServiceIpcPipeName, PipeDirection.InOut))
                    {
                        cli.Connect(2500);
                        using (StreamWriter sw = new StreamWriter(cli, Encoding.UTF8) { AutoFlush = true })
                        using (StreamReader sr = new StreamReader(cli, Encoding.UTF8))
                        {
                            sw.WriteLine("{\"cmd\":\"subscribe_agent\"}");
                            while (_running && cli.IsConnected)
                            {
                                string line = sr.ReadLine();
                                if (line == null) break;
                                if (string.IsNullOrWhiteSpace(line)) continue;
                                Dictionary<string, object> msg = ser.Deserialize<Dictionary<string, object>>(line);
                                if (msg == null || !msg.ContainsKey("cmd")) continue;
                                string cmd = msg["cmd"] != null ? msg["cmd"].ToString() : "";
                                if (cmd == "toast")
                                {
                                    ToastPayload tp = new ToastPayload();
                                    tp.id = GetStr(msg, "id");
                                    tp.kind = GetStr(msg, "kind", "info");
                                    tp.title = GetStr(msg, "title");
                                    tp.subtitle = GetStr(msg, "subtitle");
                                    tp.badge = GetStr(msg, "badge");
                                    tp.meta = GetStr(msg, "meta");
                                    tp.progress = msg.ContainsKey("progress") ? Convert.ToInt32(msg["progress"]) : -1;
                                    tp.duration_ms = msg.ContainsKey("duration_ms") ? Convert.ToInt32(msg["duration_ms"]) : 4000;
                                    tp.sound = GetStr(msg, "sound");
                                    tp.file_path = GetStr(msg, "file_path");
                                    tp.folder_path = GetStr(msg, "folder_path");
                                    ToastManager.ShowOrUpdate(tp);
                                }
                                else if (cmd == "pair_prompt")
                                {
                                    string devId = GetStr(msg, "device_id");
                                    string devName = GetStr(msg, "device_name", "Mobile Device");
                                    string ip = GetStr(msg, "ip");
                                    if (Program.UiHost != null && !Program.UiHost.IsDisposed)
                                    {
                                        Program.UiHost.BeginInvoke((MethodInvoker)delegate
                                        {
                                            PairingDialogForm dlg = new PairingDialogForm(devId, devName, ip);
                                            dlg.Show();
                                            dlg.Activate();
                                        });
                                    }
                                }
                            }
                        }
                    }
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(2000);
                }
            }
        }

        private static string GetStr(Dictionary<string, object> d, string key, string def = "")
        {
            return (d != null && d.ContainsKey(key) && d[key] != null) ? d[key].ToString() : def;
        }
    }

    internal sealed class UnlockSetupForm : Form
    {
        private readonly TextBox _txtDomain;
        private readonly TextBox _txtUser;
        private readonly TextBox _txtPassword;
        private readonly Label _lblStatus;
        private readonly Label _lblResult;

        public static void ShowDialogStandalone()
        {
            using (UnlockSetupForm f = new UnlockSetupForm())
            {
                Application.Run(f);
            }
        }

        public UnlockSetupForm()
        {
            Text = "PC Controller — Remote Unlock Setup";
            Size = new Size(460, 390);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            BackColor = Color.FromArgb(15, 19, 28);
            ForeColor = Color.FromArgb(241, 245, 249);
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            try { if (Program.AppIcon != null) Icon = Program.AppIcon; } catch { }

            Label title = new Label
            {
                Text = "Phone Remote Unlock Setup (Safe Opt-In)",
                Font = new Font("Segoe UI", 13f, FontStyle.Bold),
                ForeColor = Color.FromArgb(56, 189, 248),
                Location = new Point(22, 18),
                AutoSize = true
            };
            Controls.Add(title);

            _lblStatus = new Label
            {
                Location = new Point(22, 50),
                Size = new Size(402, 48),
                ForeColor = Color.FromArgb(148, 163, 184),
                Text = BuildStatusSummary()
            };
            Controls.Add(_lblStatus);

            Label lDom = new Label { Text = "Domain (. for local account):", Location = new Point(22, 108), AutoSize = true, ForeColor = Color.FromArgb(203, 213, 225) };
            _txtDomain = new TextBox
            {
                Location = new Point(22, 130), Size = new Size(125, 26),
                Text = ".", BackColor = Color.FromArgb(30, 38, 54), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle
            };

            Label lUsr = new Label { Text = "Windows Username:", Location = new Point(162, 108), AutoSize = true, ForeColor = Color.FromArgb(203, 213, 225) };
            _txtUser = new TextBox
            {
                Location = new Point(162, 130), Size = new Size(262, 26),
                Text = Environment.UserName, BackColor = Color.FromArgb(30, 38, 54), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle
            };

            Label lPwd = new Label { Text = "Microsoft / Windows Password (NOT Hello PIN):", Location = new Point(22, 168), AutoSize = true, ForeColor = Color.FromArgb(203, 213, 225) };
            _txtPassword = new TextBox
            {
                Location = new Point(22, 190), Size = new Size(402, 26),
                UseSystemPasswordChar = true, BackColor = Color.FromArgb(30, 38, 54), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle
            };

            Controls.Add(lDom); Controls.Add(_txtDomain);
            Controls.Add(lUsr); Controls.Add(_txtUser);
            Controls.Add(lPwd); Controls.Add(_txtPassword);

            Label note = new Label
            {
                Location = new Point(22, 224), Size = new Size(402, 42),
                Font = new Font("Segoe UI", 8.1f),
                ForeColor = Color.FromArgb(148, 163, 184),
                Text = "Verified locally via LogonUserW and encrypted with DPAPI (SYSTEM + Admins ACL). Credential Provider stays OFF until verification succeeds and auto-pauses after 3 failed attempts."
            };
            Controls.Add(note);

            _lblResult = new Label
            {
                Location = new Point(22, 268), Size = new Size(402, 28),
                ForeColor = Color.FromArgb(52, 211, 153),
                Text = ""
            };
            Controls.Add(_lblResult);

            Button btnSave = new Button
            {
                Text = "Verify, Save && Enable",
                Location = new Point(22, 302), Size = new Size(185, 36),
                FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(16, 185, 129), ForeColor = Color.White,
                Font = new Font("Segoe UI", 9.3f, FontStyle.Bold)
            };
            btnSave.FlatAppearance.BorderSize = 0;
            btnSave.Click += OnSaveClick;

            Button btnDisable = new Button
            {
                Text = "Disable Safely",
                Location = new Point(216, 302), Size = new Size(118, 36),
                FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(127, 29, 29), ForeColor = Color.White
            };
            btnDisable.FlatAppearance.BorderSize = 0;
            btnDisable.Click += OnClearClick;

            Button btnClose = new Button
            {
                Text = "Close",
                Location = new Point(342, 302), Size = new Size(82, 36),
                FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(51, 65, 85), ForeColor = Color.White
            };
            btnClose.FlatAppearance.BorderSize = 0;
            btnClose.Click += delegate { Close(); };

            Controls.Add(btnSave); Controls.Add(btnDisable); Controls.Add(btnClose);
            AcceptButton = btnSave;
        }

        private static string BuildStatusSummary()
        {
            bool svc = MachinePaths.IsServiceInstalled();
            bool cpReg = MachinePaths.IsCredentialProviderInstalled();
            bool cpDis = MachinePaths.IsCredentialProviderDisabled();
            Dictionary<string, object> meta = UnlockVault.GetMetadata();
            bool cfg = meta.ContainsKey("configured") && Convert.ToBoolean(meta["configured"]);
            return string.Format(
                "Service: {0}  |  Remote Unlock: {1}\nSaved Vault: {2}",
                svc ? "INSTALLED" : "NOT INSTALLED",
                (cpReg && !cpDis) ? "ENABLED" : "DISABLED (SAFE)",
                cfg ? ("CONFIGURED (" + meta["username"] + ")") : "NOT CONFIGURED YET");
        }

        private void OnSaveClick(object sender, EventArgs e)
        {
            string dom = _txtDomain.Text.Trim();
            if (string.IsNullOrEmpty(dom)) dom = ".";
            string usr = _txtUser.Text.Trim();
            string pwd = _txtPassword.Text;

            if (!MachinePaths.IsRunningAsAdmin())
            {
                _lblResult.ForeColor = Color.FromArgb(251, 191, 36);
                _lblResult.Text = "Run as Administrator required (right-click shortcut -> Run as administrator).";
                return;
            }

            if (Program.AgentMode)
            {
                Dictionary<string, object> req = new Dictionary<string, object>
                {
                    { "cmd", "unlock_save" },
                    { "domain", dom },
                    { "username", usr },
                    { "password", pwd },
                    { "enable", true }
                };
                Dictionary<string, object> resp = ServiceAgentBridge.SendCommand(req, 8000);
                if (resp != null && resp.ContainsKey("status") && resp["status"].ToString() == "success")
                {
                    _txtPassword.Text = "";
                    _lblResult.ForeColor = Color.FromArgb(52, 211, 153);
                    _lblResult.Text = resp.ContainsKey("message") ? resp["message"].ToString() : "Verified, saved & ENABLED!";
                    _lblStatus.Text = BuildStatusSummary();
                    return;
                }
                else if (resp != null && resp.ContainsKey("message"))
                {
                    _lblResult.ForeColor = Color.FromArgb(248, 113, 113);
                    _lblResult.Text = resp["message"].ToString();
                    return;
                }
            }

            string err;
            if (UnlockVault.SaveCredentials(dom, usr, pwd, out err))
            {
                string enErr;
                bool enOk = MachinePaths.EnableRemoteUnlock(out enErr);
                _txtPassword.Text = "";
                _lblResult.ForeColor = enOk ? Color.FromArgb(52, 211, 153) : Color.FromArgb(251, 191, 36);
                _lblResult.Text = enOk ? "Verified, saved (DPAPI) & ENABLED safely!" : ("Saved, but enable failed: " + enErr);
                _lblStatus.Text = BuildStatusSummary();
            }
            else
            {
                _lblResult.ForeColor = Color.FromArgb(248, 113, 113);
                _lblResult.Text = err;
            }
        }

        private void OnClearClick(object sender, EventArgs e)
        {
            if (!MachinePaths.IsRunningAsAdmin())
            {
                _lblResult.ForeColor = Color.FromArgb(251, 191, 36);
                _lblResult.Text = "Run as Administrator required (right-click shortcut -> Run as administrator).";
                return;
            }

            if (Program.AgentMode)
            {
                ServiceAgentBridge.SendCommand(new Dictionary<string, object> { { "cmd", "unlock_disable" } }, 4000);
                ServiceAgentBridge.SendCommand(new Dictionary<string, object> { { "cmd", "unlock_clear" } }, 3000);
            }
            MachinePaths.DisableRemoteUnlock(true);
            UnlockVault.ClearCredentials();
            _txtPassword.Text = "";
            _lblResult.ForeColor = Color.FromArgb(251, 191, 36);
            _lblResult.Text = "Remote Unlock disabled, unregistered & vault cleared.";
            _lblStatus.Text = BuildStatusSummary();
        }
    }
}
#endif
