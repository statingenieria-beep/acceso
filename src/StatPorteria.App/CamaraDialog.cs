using System.Drawing.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace StatPorteria.App;

/// <summary>
/// Muestra la cámara del PC en vivo y captura una foto del visitante.
/// La foto resultante queda en <see cref="FotoJpg"/>, ya reducida.
/// </summary>
internal sealed class CamaraDialog : Form
{
    private readonly ComboBox _camaras = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320, DisplayMember = nameof(MediaFrameSourceGroup.DisplayName) };
    private readonly PictureBox _vista = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black };
    private readonly Label _estado = new() { AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(12, 6, 0, 0) };
    private readonly Button _capturar;
    private readonly Button _repetir;
    private readonly Button _usar;

    private readonly object _lock = new();
    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private Bitmap? _ultimo;       // último cuadro recibido (lo protege _lock)
    private Bitmap? _capturada;    // cuadro congelado al pulsar Capturar
    private bool _pintando;

    public byte[]? FotoJpg { get; private set; }

    public CamaraDialog()
    {
        Text = "Tomar foto del visitante";
        Font = Ui.Base;
        Size = new Size(760, 620);
        MinimumSize = new Size(560, 460);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;

        var arriba = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(12, 10, 12, 6), WrapContents = false };
        arriba.Controls.Add(new Label { Text = "Cámara:", AutoSize = true, Margin = new Padding(0, 6, 6, 0) });
        arriba.Controls.Add(_camaras);
        arriba.Controls.Add(_estado);

        _capturar = Ui.Button("Capturar (Espacio)", (_, _) => Capturar(), primary: true);
        _repetir = Ui.Button("Repetir", (_, _) => Repetir());
        _usar = Ui.Button("Usar esta foto", (_, _) => Usar(), primary: true);
        var cancelar = Ui.Button("Cancelar", (_, _) => DialogResult = DialogResult.Cancel);
        _repetir.Enabled = _usar.Enabled = _capturar.Enabled = false;

        var abajo = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(12, 8, 12, 12), FlowDirection = FlowDirection.RightToLeft };
        abajo.Controls.Add(cancelar);
        abajo.Controls.Add(_usar);
        abajo.Controls.Add(_repetir);
        abajo.Controls.Add(_capturar);

        Controls.Add(_vista);
        Controls.Add(arriba);
        Controls.Add(abajo);
        CancelButton = cancelar;
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Space) return;
            e.SuppressKeyPress = true;
            if (_capturada is null) Capturar(); else Usar();
        };

        Shown += async (_, _) => await BuscarCamaras();
        _camaras.SelectedIndexChanged += async (_, _) => await Iniciar();
        FormClosing += async (_, _) => await Detener();
        Ui.Escalar(this);
    }

    private async Task BuscarCamaras()
    {
        try
        {
            _estado.Text = "Buscando cámaras…";
            var grupos = await MediaFrameSourceGroup.FindAllAsync();
            var color = grupos.Where(g => g.SourceInfos.Any(i => i.SourceKind == MediaFrameSourceKind.Color)).ToList();
            if (color.Count == 0)
            {
                _estado.Text = "No se encontró ninguna cámara conectada.";
                return;
            }
            _camaras.Items.AddRange(color.Cast<object>().ToArray());
            _camaras.SelectedIndex = 0; // dispara Iniciar
        }
        catch (Exception ex)
        {
            _estado.Text = "No se pudo consultar las cámaras: " + ex.Message;
        }
    }

    private async Task Iniciar()
    {
        await Detener();
        if (_camaras.SelectedItem is not MediaFrameSourceGroup grupo) return;
        _estado.Text = "Iniciando cámara…";
        Repetir();

        try
        {
            var capture = new MediaCapture();
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                SourceGroup = grupo,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                StreamingCaptureMode = StreamingCaptureMode.Video,
            });
            _capture = capture;

            var fuente = capture.FrameSources.Values.First(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
            _reader = await capture.CreateFrameReaderAsync(fuente, MediaEncodingSubtypes.Bgra8);
            _reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            _reader.FrameArrived += CuadroRecibido;
            var status = await _reader.StartAsync();
            if (status != MediaFrameReaderStartStatus.Success)
            {
                _estado.Text = "La cámara está ocupada o no está disponible. Cierra otras aplicaciones que la usen.";
                return;
            }
            _estado.Text = "Encuadra el rostro y pulsa Capturar.";
            _capturar.Enabled = true;
        }
        catch (UnauthorizedAccessException)
        {
            _estado.Text = "Windows bloqueó la cámara.";
            MessageBox.Show(this,
                "Windows no permite que esta aplicación use la cámara.\n\n" +
                "Abre Configuración > Privacidad y seguridad > Cámara y activa " +
                "\"Permitir que las aplicaciones de escritorio accedan a la cámara\".",
                "Permiso de cámara", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            _estado.Text = "No se pudo iniciar la cámara: " + ex.Message;
        }
    }

    private void CuadroRecibido(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        using var frame = sender.TryAcquireLatestFrame();
        var source = frame?.VideoMediaFrame?.SoftwareBitmap;
        if (source is null) return;

        Bitmap bmp;
        using (var sb = source.BitmapPixelFormat == BitmapPixelFormat.Bgra8
                   ? SoftwareBitmap.Copy(source)
                   : SoftwareBitmap.Convert(source, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore))
        {
            bmp = ABitmap(sb);
        }

        lock (_lock)
        {
            _ultimo?.Dispose();
            _ultimo = bmp;
            if (_pintando || IsDisposed) return;
            _pintando = true;
        }
        try { BeginInvoke(Pintar); } catch (InvalidOperationException) { }
    }

    private static Bitmap ABitmap(SoftwareBitmap sb)
    {
        var w = sb.PixelWidth;
        var h = sb.PixelHeight;
        var buffer = new Windows.Storage.Streams.Buffer((uint)(w * h * 4));
        sb.CopyToBuffer(buffer);
        var bytes = buffer.ToArray();

        var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            var srcStride = bytes.Length / h;
            for (var y = 0; y < h; y++)
                System.Runtime.InteropServices.Marshal.Copy(bytes, y * srcStride, data.Scan0 + y * data.Stride, Math.Min(srcStride, data.Stride));
        }
        finally { bmp.UnlockBits(data); }
        return bmp;
    }

    private void Pintar()
    {
        Bitmap? copia;
        lock (_lock)
        {
            _pintando = false;
            copia = _capturada is null ? (Bitmap?)_ultimo?.Clone() : null;
        }
        if (copia is null) return;
        var anterior = _vista.Image;
        _vista.Image = copia;
        anterior?.Dispose();
    }

    private void Capturar()
    {
        lock (_lock)
        {
            if (_ultimo is null) return;
            _capturada = (Bitmap)_ultimo.Clone();
        }
        var anterior = _vista.Image;
        _vista.Image = (Bitmap)_capturada.Clone();
        anterior?.Dispose();
        _estado.Text = "Foto capturada. Úsala o repítela.";
        _capturar.Enabled = false;
        _repetir.Enabled = _usar.Enabled = true;
    }

    private void Repetir()
    {
        lock (_lock)
        {
            _capturada?.Dispose();
            _capturada = null;
        }
        _repetir.Enabled = _usar.Enabled = false;
        _capturar.Enabled = _reader is not null;
        if (_reader is not null) _estado.Text = "Encuadra el rostro y pulsa Capturar.";
    }

    private void Usar()
    {
        Bitmap? foto;
        lock (_lock) foto = _capturada;
        if (foto is null) return;
        if (Ui.Try(this, () => FotoJpg = FotoPreparada.AJpg(foto)))
            DialogResult = DialogResult.OK;
    }

    private async Task Detener()
    {
        var reader = _reader;
        var capture = _capture;
        _reader = null;
        _capture = null;
        _capturar.Enabled = false;
        if (reader is not null)
        {
            reader.FrameArrived -= CuadroRecibido;
            try { await reader.StopAsync(); } catch { /* la cámara ya se cerró */ }
            reader.Dispose();
        }
        capture?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_lock)
            {
                _ultimo?.Dispose();
                _capturada?.Dispose();
                _ultimo = _capturada = null;
            }
            _vista.Image?.Dispose();
        }
        base.Dispose(disposing);
    }
}
