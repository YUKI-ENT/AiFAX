using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace AiFAX;

sealed class TaskbarBadge
{
    public static readonly int ButtonCreated = RegisterWindowMessage("TaskbarButtonCreated");
    nint window;
    int displayed = -1;

    public void Attach(nint handle, int count)
    {
        window = handle;
        displayed = -1;
        Update(count);
    }

    public void Detach() => window = 0;

    public void Update(int count)
    {
        if (window == 0 || displayed == count) return;
        ITaskbarList3? taskbar = null;
        nint icon = 0;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11D0-958A-006097C9A090"))!;
            taskbar = (ITaskbarList3)Activator.CreateInstance(type)!;
            taskbar.HrInit();
            if (count > 0)
            {
                using var bitmap = Draw(count);
                icon = bitmap.GetHicon();
            }
            taskbar.SetOverlayIcon(window, icon, $"未読FAX {count}件");
            displayed = count;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            // Explorer may be restarting. TaskbarButtonCreated will request a fresh overlay.
            System.Diagnostics.Debug.WriteLine(ex);
        }
        finally
        {
            if (icon != 0) DestroyIcon(icon);
            if (taskbar != null) Marshal.ReleaseComObject(taskbar);
        }
    }

    static Bitmap Draw(int count)
    {
        var bitmap = new Bitmap(32, 32);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.FillEllipse(Brushes.White, 0, 0, 32, 32);
        using var red = new SolidBrush(Color.FromArgb(211, 15, 45));
        graphics.FillEllipse(red, 1, 1, 30, 30);
        using var font = new FontFamily("Segoe UI");
        using var glyph = new GraphicsPath();
        glyph.AddString(count > 9 ? "9+" : count.ToString(), font, (int)FontStyle.Bold, 32,
            Point.Empty, StringFormat.GenericTypographic);
        var bounds = glyph.GetBounds();
        float scale = Math.Min(24 / bounds.Width, 19 / bounds.Height);
        using var transform = new Matrix();
        transform.Translate(16, 16);
        transform.Scale(scale, scale);
        transform.Translate(-bounds.Left - bounds.Width / 2, -bounds.Top - bounds.Height / 2);
        glyph.Transform(transform);
        graphics.FillPath(Brushes.White, glyph);
        return bitmap;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(nint icon);

    [ComImport, Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList3
    {
        void HrInit();
        // Unused slots in ITaskbarList, ITaskbarList2 and ITaskbarList3, in COM vtable order.
        void AddTab();
        void DeleteTab();
        void ActivateTab();
        void SetActiveAlt();
        void MarkFullscreenWindow();
        void SetProgressValue();
        void SetProgressState();
        void RegisterTab();
        void UnregisterTab();
        void SetTabOrder();
        void SetTabActive();
        void ThumbBarAddButtons();
        void ThumbBarUpdateButtons();
        void ThumbBarSetImageList();
        void SetOverlayIcon(nint hwnd, nint icon, [MarshalAs(UnmanagedType.LPWStr)] string description);
    }
}
