using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Codale.Mcp.Computer;

/// <summary>
/// The small always-on-top "Codale is using your PC" pill with the current action and a Stop button,
/// so the user knows who is moving the mouse and can end it. It never takes focus, is left out of
/// screenshots (WDA_EXCLUDEFROMCAPTURE), and lives on its own UI thread so the tools never wait on it.
/// It shows on the first action and hides after <see cref="IdleHide"/> without one, or when Codale
/// reports the turn has ended.
/// </summary>
internal sealed class ActivityPill
{
    private static readonly TimeSpan IdleHide = TimeSpan.FromSeconds(10);

    private readonly Func<AppState?> _status;
    private readonly Action _stopPressed;
    private PillForm? _form;
    private DateTime _lastAction;

    /// <param name="status">Asks Codale whether the turn is still running (null when unknown).</param>
    /// <param name="stopPressed">Runs (on a pool thread) when the user presses Stop.</param>
    public ActivityPill(Func<AppState?> status, Action stopPressed)
    {
        _status = status;
        _stopPressed = stopPressed;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                Application.EnableVisualStyles();
                _form = new PillForm(() => ThreadPool.QueueUserWorkItem(_ => _stopPressed()));
                _ = _form.Handle; // create the window now, so Invoke works from other threads
                var timer = new System.Windows.Forms.Timer { Interval = 2000 };
                timer.Tick += (_, _) => Tick();
                timer.Start();
                ready.Set();
                Application.Run();
            }
            catch (Exception ex)
            {
                // A desktop without a UI (service session) gets no pill; the tools keep working.
                Console.Error.WriteLine("computer-use: activity pill unavailable: " + ex.Message);
                _form = null;
                ready.Set();
            }
        })
        {
            IsBackground = true,
            Name = "Codale activity pill",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait(TimeSpan.FromSeconds(5));
    }

    /// <summary>True when the pill is kept out of screenshots by the OS; otherwise it is hidden around each capture.</summary>
    public bool ExcludedFromCapture => _form?.Excluded ?? true;

    /// <summary>Shows the pill with the action, e.g. "Clicking at 640,212".</summary>
    public void Show(string action)
    {
        _lastAction = DateTime.UtcNow;
        Post(f => f.ShowAction(action));
    }

    public void Hide() => Post(f => f.Hide());

    /// <summary>Moves the pill to the other screen edge when a click is about to land on it.</summary>
    public void Avoid(int x, int y) => Run(() =>
    {
        if (_form is { Visible: true } f && Rectangle.Inflate(f.Bounds, 8, 8).Contains(x, y)) f.SwapEdge();
        return 0;
    });

    /// <summary>Runs <paramref name="capture"/> with the pill hidden when the OS cannot leave it out of captures.</summary>
    public T WithoutPill<T>(Func<T> capture)
    {
        if (ExcludedFromCapture || _form is not { } f || !Run(() => f.Visible)) return capture();
        Run(() => { f.Hide(); return 0; });
        try
        {
            Thread.Sleep(60);
            return capture();
        }
        finally
        {
            Run(() => { f.ShowNoActivate(); return 0; });
        }
    }

    private void Tick()
    {
        if (_form is not { Visible: true }) return;
        if (DateTime.UtcNow - _lastAction > IdleHide)
        {
            _form.Hide();
            return;
        }

        // Asked off the UI thread: the pipe call must not freeze the pill.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (_status() is { Busy: false }) Post(f => f.Hide());
        });
    }

    private void Post(Action<PillForm> action)
    {
        if (_form is not { IsDisposed: false } f) return;
        try
        {
            f.BeginInvoke(() => action(f));
        }
        catch (InvalidOperationException)
        {
        }
    }

    private T Run<T>(Func<T> func)
    {
        if (_form is not { IsDisposed: false } f) return default!;
        try
        {
            return f.InvokeRequired ? (T)f.Invoke(func) : func();
        }
        catch (InvalidOperationException)
        {
            return default!;
        }
    }

    private sealed class PillForm : Form
    {
        private const int WsExNoActivate = 0x08000000, WsExToolWindow = 0x00000080, WsExTopmost = 0x00000008;

        private readonly Label _text;
        private readonly Button _stop;
        private bool _bottom;

        public PillForm(Action stop)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = Color.FromArgb(32, 32, 36);
            Padding = new Padding(14, 6, 6, 6);
            Font = new Font("Segoe UI", 9.5f);

            var dot = new Panel { Width = 10, Height = 10, BackColor = Color.FromArgb(255, 99, 71), Margin = new Padding(0, 9, 8, 0) };
            dot.Paint += (_, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.Clear(BackColor);
                using var brush = new SolidBrush(Color.FromArgb(255, 99, 71));
                e.Graphics.FillEllipse(brush, 0, 0, dot.Width - 1, dot.Height - 1);
            };

            _text = new Label
            {
                AutoSize = true,
                ForeColor = Color.White,
                Text = "Codale is using your PC",
                Margin = new Padding(0, 5, 12, 0),
                MaximumSize = new Size(520, 0),
                AutoEllipsis = true,
            };

            _stop = new Button
            {
                Text = "Stop",
                AutoSize = true,
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White,
                BackColor = Color.FromArgb(196, 43, 28),
                Margin = new Padding(0),
                Padding = new Padding(8, 0, 8, 0),
                Cursor = Cursors.Hand,
                TabStop = false,
            };
            _stop.FlatAppearance.BorderSize = 0;
            _stop.Click += (_, _) =>
            {
                _text.Text = "Stopping…";
                stop();
            };

            var row = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = BackColor,
                Margin = new Padding(0),
            };
            row.Controls.AddRange([dot, _text, _stop]);
            Controls.Add(row);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
        }

        public bool Excluded { get; private set; }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WsExNoActivate | WsExToolWindow | WsExTopmost;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Excluded = Native.SetWindowDisplayAffinity(Handle, Native.WdaExcludeFromCapture);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            using var path = new GraphicsPath();
            var r = Math.Min(Height, 40);
            path.AddArc(0, 0, r, r, 90, 180);
            path.AddArc(Width - r - 1, 0, r, r, 270, 180);
            path.CloseFigure();
            Region = new Region(path);
            Place();
        }

        public void ShowAction(string action)
        {
            _text.Text = "Codale is using your PC · " + action;
            if (_stop.Enabled is false) _stop.Enabled = true;
            if (!Visible) ShowNoActivate();
            Place();
        }

        public void ShowNoActivate()
        {
            Visible = true; // ShowWithoutActivation: shown without taking focus
            Place();
        }

        public void SwapEdge()
        {
            _bottom = !_bottom;
            Place();
        }

        private void Place()
        {
            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
            var x = area.Left + (area.Width - Width) / 2;
            var y = _bottom ? area.Bottom - Height - 12 : area.Top + 12;
            if (Location != new Point(x, y)) Location = new Point(x, y);
        }
    }
}
