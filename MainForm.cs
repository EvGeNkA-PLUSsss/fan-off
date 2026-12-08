using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;
using LibreHardwareMonitor.Hardware;

namespace FanOff
{
    internal sealed class FanEntry
    {
        public string Display;
        public string Identifier;
        public ISensor Fan;          // датчик оборотов (может быть null)
        public ISensor ControlSensor; // канал управления PWM (может быть null)
        public float? OriginalPercent;
        public bool Modified;
    }

    internal sealed class MainForm : Form
    {
        private const float HotCpuLimit = 80f;   // °C: аварийное восстановление оборотов
        private const float HotGpuLimit = 85f;

        private Computer _computer;
        private readonly List<IHardware> _hardware = new List<IHardware>();
        private readonly List<FanEntry> _fans = new List<FanEntry>();
        private ISensor _cpuTemp;
        private ISensor _gpuTemp;

        private DataGridView _grid;
        private Label _lblWarn;
        private Label _lblTemps;
        private Label _lblStatus;
        private TextBox _log;
        private Button _btnOff;
        private Button _btn20;
        private Button _btn50;
        private Button _btnRestore;
        private Button _btnRefresh;
        private CheckBox _chkKeepOff;
        private bool _keepOff;
        private System.Windows.Forms.Timer _timer;

        private readonly StringBuilder _logLines = new StringBuilder();
        private readonly string _logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fanoff.log");
        private bool _restoring;
        private bool _hotWarned;

        public MainForm()
        {
            Text = "Fan Off — обороты вентиляторов и отключение";
            ClientSize = new Size(880, 600);
            MinimumSize = new Size(780, 520);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9f);
            BuildUi();
            Load += (s, e) => OnLoaded();
            FormClosing += OnFormClosing;
            Application.ApplicationExit += (s, e) => { if (!_keepOff) RestoreAll("при выходе"); };
        }

        // ---------------------------------------------------------------- UI

        private void BuildUi()
        {
            _lblWarn = new Label
            {
                Dock = DockStyle.Top,
                Height = 58,
                Padding = new Padding(10, 8, 10, 6),
                BackColor = Color.FromArgb(255, 242, 224),
                ForeColor = Color.FromArgb(120, 55, 0),
                Text = "Осторожно: полное отключение вентилятора может перегреть и повредить ПК.\r\n" +
                       "Если это вентилятор процессора — не оставляйте его выключенным. Обороты автоматически " +
                       "восстанавливаются при закрытии программы и при перегреве CPU > " + HotCpuLimit + " °C."
            };

            _lblTemps = new Label
            {
                Dock = DockStyle.Top,
                Height = 34,
                Padding = new Padding(10, 6, 10, 0),
                Font = new Font("Segoe UI", 11f, FontStyle.Bold),
                Text = "Температуры: —"
            };

            _lblStatus = new Label
            {
                Dock = DockStyle.Top,
                Height = 24,
                Padding = new Padding(10, 2, 10, 0),
                ForeColor = Color.DimGray,
                Text = "Инициализация..."
            };

            _grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                RowHeadersVisible = false,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                MultiSelect = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                BackgroundColor = Color.White,
                BorderStyle = BorderStyle.None,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
            };
            _grid.Columns.Add("name", "Вентилятор (канал управления)");
            _grid.Columns.Add("rpm", "Обороты, об/мин");
            _grid.Columns.Add("pwm", "PWM, %");
            _grid.Columns[0].FillWeight = 58;
            _grid.Columns[1].FillWeight = 21;
            _grid.Columns[2].FillWeight = 21;
            _grid.SelectionChanged += (s, e) => UpdateButtons();

            _btnOff = MakeButton("Выключить (0%)", Color.FromArgb(200, 45, 55), Color.White, (s, e) => ApplyPercent(0f));
            _btn20 = MakeButton("20%", Color.FromArgb(245, 245, 245), Color.Black, (s, e) => ApplyPercent(20f));
            _btn50 = MakeButton("50%", Color.FromArgb(245, 245, 245), Color.Black, (s, e) => ApplyPercent(50f));
            _btnRestore = MakeButton("Вернуть обороты", Color.FromArgb(235, 235, 235), Color.Black, (s, e) => RestoreAll("вручную"));
            _btnRefresh = MakeButton("Обновить датчики", Color.FromArgb(235, 235, 235), Color.Black, (s, e) => Enumerate());

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 50,
                Padding = new Padding(6, 6, 6, 6),
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false
            };
            buttons.Controls.Add(_btnOff);
            buttons.Controls.Add(_btn20);
            buttons.Controls.Add(_btn50);
            buttons.Controls.Add(_btnRestore);
            buttons.Controls.Add(_btnRefresh);

            _chkKeepOff = new CheckBox
            {
                Text = "Оставить выключенным после закрытия",
                AutoSize = true,
                Margin = new Padding(16, 9, 0, 0),
                ForeColor = Color.Firebrick
            };
            _chkKeepOff.CheckedChanged += OnKeepOffChanged;
            buttons.Controls.Add(_chkKeepOff);

            _log = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.FromArgb(250, 250, 250),
                Font = new Font("Consolas", 8.5f),
                BorderStyle = BorderStyle.FixedSingle
            };

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 190 };
            bottom.Controls.Add(_log);
            bottom.Controls.Add(buttons);

            Controls.Add(_grid);
            Controls.Add(bottom);
            Controls.Add(_lblStatus);
            Controls.Add(_lblTemps);
            Controls.Add(_lblWarn);

            UpdateButtons();
        }

        private static Button MakeButton(string text, Color back, Color fore, EventHandler onClick)
        {
            var b = new Button
            {
                Text = text,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(10, 4, 10, 4),
                Margin = new Padding(0, 0, 8, 0),
                BackColor = back,
                ForeColor = fore,
                UseVisualStyleBackColor = false,
                FlatStyle = FlatStyle.Flat
            };
            b.Click += onClick;
            return b;
        }

        // ------------------------------------------------------------ startup

        private void OnLoaded()
        {
            bool admin = IsElevated();
            Log("Fan Off запущен. Права администратора: " + (admin ? "да" : "НЕТ"));
            Log("Файл журнала: " + _logPath);

            if (!admin)
            {
                _lblStatus.Text = "Нет прав администратора: управление вентиляторами недоступно. Перезапустите с повышением прав (UAC).";
                _lblStatus.ForeColor = Color.Firebrick;
                Log("ВНИМАНИЕ: без прав администратора драйвер доступа к чипу вентиляторов не загрузится.");
            }

            InitHardware();

            _timer = new System.Windows.Forms.Timer { Interval = 1000 };
            _timer.Tick += (s, e) => RefreshData();
            _timer.Start();
        }

        private void InitHardware()
        {
            try
            {
                _computer = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    IsMotherboardEnabled = true,
                    IsControllerEnabled = true,
                    IsMemoryEnabled = false,
                    IsStorageEnabled = false,
                    IsNetworkEnabled = false,
                    IsPsuEnabled = false,
                    IsBatteryEnabled = false
                };
                _computer.Open();

                _hardware.Clear();
                foreach (var hw in _computer.Hardware) CollectHardware(hw);

                Log("Найдены устройства: " + string.Join(", ", _computer.Hardware.Select(h => h.Name)));
                Enumerate();
            }
            catch (Exception ex)
            {
                Log("ОШИБКА инициализации датчиков: " + ex.GetType().Name + ": " + ex.Message);
                _lblStatus.Text = "Не удалось открыть датчики. Скорее всего, нужны права администратора.";
                _lblStatus.ForeColor = Color.Firebrick;
            }
        }

        private void CollectHardware(IHardware hw)
        {
            _hardware.Add(hw);
            if (hw.SubHardware != null)
                foreach (var sub in hw.SubHardware) CollectHardware(sub);
        }

        // ------------------------------------------------------- enumeration

        private void Enumerate()
        {
            if (_computer == null) return;

            var selectedId = SelectedEntry()?.Identifier;

            _fans.Clear();
            _cpuTemp = null;
            _gpuTemp = null;

            foreach (var hw in _hardware)
            {
                try { hw.Update(); } catch { }

                var fans = hw.Sensors.Where(s => s.SensorType == SensorType.Fan).ToList();
                var controls = hw.Sensors
                    .Where(s => s.SensorType == SensorType.Control && s.Control != null)
                    .ToList();

                foreach (var c in controls)
                {
                    int idx = SensorIndex(c.Identifier.ToString());
                    var fan = fans.FirstOrDefault(f => SensorIndex(f.Identifier.ToString()) == idx);
                    _fans.Add(new FanEntry
                    {
                        Display = hw.Name + " — " + c.Name,
                        Identifier = c.Identifier.ToString(),
                        Fan = fan,
                        ControlSensor = c
                    });
                }

                foreach (var f in fans)
                {
                    if (_fans.Any(x => x.Fan == f)) continue;
                    _fans.Add(new FanEntry
                    {
                        Display = hw.Name + " — " + f.Name,
                        Identifier = f.Identifier.ToString(),
                        Fan = f,
                        ControlSensor = null
                    });
                }

                if (_cpuTemp == null)
                {
                    _cpuTemp = hw.Sensors.FirstOrDefault(s =>
                        s.SensorType == SensorType.Temperature && s.Value.HasValue &&
                        (s.Name.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         s.Name.IndexOf("Tctl", StringComparison.OrdinalIgnoreCase) >= 0));
                }
                if (_gpuTemp == null)
                {
                    _gpuTemp = hw.Sensors.FirstOrDefault(s =>
                        s.SensorType == SensorType.Temperature && s.Value.HasValue &&
                        s.Name.IndexOf("GPU Core", StringComparison.OrdinalIgnoreCase) >= 0);
                }
            }

            Log(string.Format("Каналов вентиляторов: {0}, из них с управлением: {1}",
                _fans.Count, _fans.Count(x => x.ControlSensor != null)));
            foreach (var f in _fans)
                Log("  • " + f.Display + (f.ControlSensor == null ? " (только чтение)" : " (управляемый)"));

            if (_fans.Count == 0)
            {
                Log("Вентиляторы не обнаружены. Запустите программу от имени администратора.");
                _lblStatus.Text = "Вентиляторы не найдены — проверьте права администратора.";
                _lblStatus.ForeColor = Color.Firebrick;
            }
            else
            {
                _lblStatus.Text = "Выберите вентилятор в списке и нажмите «Выключить (0%)».";
                _lblStatus.ForeColor = Color.DimGray;
            }

            RebuildGrid(selectedId);
            RefreshData();
        }

        private static int SensorIndex(string identifier)
        {
            if (string.IsNullOrEmpty(identifier)) return -1;
            int slash = identifier.LastIndexOf('/');
            if (slash < 0 || slash == identifier.Length - 1) return -1;
            int n;
            return int.TryParse(identifier.Substring(slash + 1), out n) ? n : -1;
        }

        // ------------------------------------------------------------ refresh

        private void RebuildGrid(string selectedId)
        {
            _grid.Rows.Clear();
            foreach (var f in _fans)
            {
                int i = _grid.Rows.Add(f.Display, "—", f.ControlSensor == null ? "н/д" : "—");
                _grid.Rows[i].Tag = f;
                if (f.Identifier == selectedId) _grid.Rows[i].Selected = true;
            }
            if (_grid.Rows.Count > 0 && _grid.SelectedRows.Count == 0)
                _grid.Rows[0].Selected = true;
            UpdateButtons();
        }

        private void RefreshData()
        {
            if (_computer == null) return;

            foreach (var hw in _hardware)
            {
                try { hw.Update(); } catch { }
            }

            for (int i = 0; i < _fans.Count && i < _grid.Rows.Count; i++)
            {
                var e = _fans[i];
                var row = _grid.Rows[i];
                row.Cells[1].Value = e.Fan != null && e.Fan.Value.HasValue
                    ? e.Fan.Value.Value.ToString("0")
                    : "—";
                if (e.ControlSensor == null)
                {
                    row.Cells[2].Value = "н/д";
                }
                else
                {
                    row.Cells[2].Value = e.ControlSensor.Value.HasValue
                        ? e.ControlSensor.Value.Value.ToString("0")
                        : "—";
                }
                row.Cells[2].Style.ForeColor = e.Modified ? Color.Firebrick : Color.Black;
            }

            float? cpu = _cpuTemp?.Value;
            float? gpu = _gpuTemp?.Value;
            if (cpu.HasValue && cpu.Value <= 0f) cpu = null;
            if (gpu.HasValue && gpu.Value <= 0f) gpu = null;
            _lblTemps.Text = string.Format("CPU: {0}    GPU: {1}    {2}",
                cpu.HasValue ? cpu.Value.ToString("0") + " °C" : "—",
                gpu.HasValue ? gpu.Value.ToString("0") + " °C" : "—",
                _fans.Any(x => x.Modified) ? "  ⚠ есть отключённые вентиляторы" : "");

            SafetyCheck(cpu, gpu);
        }

        private void SafetyCheck(float? cpu, float? gpu)
        {
            if (_hotWarned || _restoring) return;
            if (!_fans.Any(x => x.Modified)) return;

            bool cpuHot = cpu.HasValue && cpu.Value >= HotCpuLimit;
            bool gpuHot = gpu.HasValue && gpu.Value >= HotGpuLimit;
            if (!cpuHot && !gpuHot) return;

            _hotWarned = true;
            Log(string.Format("ПЕРЕГРЕВ: CPU {0} °C, GPU {1} °C — возвращаю обороты.",
                cpu.HasValue ? cpu.Value.ToString("0") : "—",
                gpu.HasValue ? gpu.Value.ToString("0") : "—"));
            RestoreAll("из-за перегрева");
            MessageBox.Show(this,
                "Температура достигла опасного значения, обороты вентиляторов возвращены.\n" +
                "Не отключайте вентилятор процессора.",
                "Перегрев", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // ------------------------------------------------------------ actions

        private FanEntry SelectedEntry()
        {
            if (_grid.SelectedRows.Count == 0) return null;
            return _grid.SelectedRows[0].Tag as FanEntry;
        }

        private void UpdateButtons()
        {
            var e = SelectedEntry();
            bool hasControl = e != null && e.ControlSensor != null;
            if (_btnOff != null)
            {
                _btnOff.Enabled = hasControl;
                _btn20.Enabled = hasControl;
                _btn50.Enabled = hasControl;
                _btnRestore.Enabled = _fans.Any(x => x.Modified);
            }
        }

        private void ApplyPercent(float percent)
        {
            var e = SelectedEntry();
            if (e == null)
            {
                Log("Сначала выберите вентилятор в списке.");
                return;
            }
            if (e.ControlSensor == null)
            {
                Log("«" + e.Display + "»: у этого канала нет программного управления.");
                return;
            }

            if (percent <= 0f)
            {
                var answer = MessageBox.Show(this,
                    "Выключить «" + e.Display + "» полностью (0%)?\r\n\r\n" +
                    "• Если это вентилятор процессора — ПК будет перегреваться.\r\n" +
                    "• Обороты вернутся автоматически при закрытии программы.\r\n" +
                    "• Включите вентилятор обратно, если температура пойдёт вверх.",
                    "Отключение вентилятора", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (answer != DialogResult.Yes) return;
            }

            try
            {
                if (e.OriginalPercent == null)
                    e.OriginalPercent = e.ControlSensor.Value;

                e.ControlSensor.Control.SetSoftware(percent);
                e.Modified = true;
                _hotWarned = false;
                Log(string.Format("«{0}»: установлено {1:0}% (было {2}).",
                    e.Display, percent,
                    e.OriginalPercent.HasValue ? e.OriginalPercent.Value.ToString("0") : "—"));
                RefreshData();
                UpdateButtons();
            }
            catch (Exception ex)
            {
                Log("ОШИБКА установки оборотов: " + ex.GetType().Name + ": " + ex.Message);
                MessageBox.Show(this,
                    "Не удалось установить обороты: " + ex.Message + "\r\n\r\n" +
                    "Возможно, чип управления не поддерживает запись, либо нужны права администратора.",
                    "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void RestoreAll(string reason)
        {
            if (_restoring) return;
            if (!_fans.Any(x => x.Modified)) return;

            _restoring = true;
            try
            {
                foreach (var e in _fans.Where(x => x.Modified).ToList())
                {
                    try
                    {
                        float back = e.OriginalPercent ?? 100f;
                        e.ControlSensor.Control.SetSoftware(back);
                        Log(string.Format("«{0}»: возвращено {1:0}%.", e.Display, back));
                    }
                    catch (Exception ex)
                    {
                        Log("Не удалось вернуть «" + e.Display + "»: " + ex.Message);
                    }
                    e.Modified = false;
                }
                Log("Обороты восстановлены (" + reason + ").");
            }
            finally
            {
                _restoring = false;
                _hotWarned = false;
                UpdateButtons();
            }
        }

        // -------------------------------------------------------------- misc

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (_keepOff)
            {
                Log("Закрытие: обороты оставлены без восстановления (выбран режим «оставить выключенным»).");
                return;
            }
            RestoreAll("при закрытии программы");
        }

        private void OnKeepOffChanged(object sender, EventArgs e)
        {
            if (_chkKeepOff.Checked)
            {
                var answer = MessageBox.Show(this,
                    "Если оставить вентиляторы выключенными после закрытия программы, обороты " +
                    "не восстановятся и температура может расти бесконтрольно.\r\n\r\n" +
                    "Оставить вентиляторы выключенными?",
                    "Подтверждение", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (answer != DialogResult.Yes)
                {
                    _chkKeepOff.Checked = false;
                    return;
                }
            }
            _keepOff = _chkKeepOff.Checked;
            Log(_keepOff
                ? "Режим: обороты НЕ восстанавливаются при закрытии программы."
                : "Режим: обороты восстанавливаются при закрытии программы.");
        }

        private static bool IsElevated()
        {
            using (var identity = WindowsIdentity.GetCurrent())
            {
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        private void Log(string message)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + message;
            _logLines.AppendLine(line);
            if (_logLines.Length > 20000) _logLines.Remove(0, 4000);
            if (_log != null) _log.Text = _logLines.ToString();
            try { File.AppendAllText(_logPath, line + Environment.NewLine); } catch { }
        }
    }
}
