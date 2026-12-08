using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// Uso: AuraBridge.exe [--port 8765] [--host 0.0.0.0] [--mode diagnose|full] [--no-tunnel]
Console.OutputEncoding = Encoding.UTF8; // tildes del código y mensajes en la consola de Windows
Console.Title = "AuraBridge";
var opts = ParseArgs(args);
if (!int.TryParse(opts.GetValueOrDefault("port", "8765"), out var port) || port is < 1 or > 65535)
{
    Console.WriteLine("Puerto inválido. Uso: --port 1-65535");
    return;
}
var host = opts.GetValueOrDefault("host", "0.0.0.0");
var fullMode = opts.GetValueOrDefault("mode", "full") != "diagnose";
var logPath = Path.Combine(AppContext.BaseDirectory, $"aurabridge-{DateTime.Now:yyyyMMdd-HHmmss}.log");

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls($"http://{host}:{port}");
var app = builder.Build();

app.MapGet("/mcp", () => Results.StatusCode(405));
// Descubrimiento desde el teléfono: sin datos del equipo ni del token.
app.MapGet("/health", () => Results.Json(new JsonObject { ["name"] = "aurabridge", ["version"] = "0.5.0" }));
// El teléfono cambia el código que muestra la pantalla del PC por un token de sesión.
app.MapPost("/pair", async (HttpContext ctx) =>
{
    var body = await ReadJson(ctx.Request.Body);
    if (body is not JsonObject) return Results.BadRequest();
    var result = Pairing.TryPair(AsStr(body["code"]) ?? "",ctx.Connection.RemoteIpAddress?.ToString());
    return result.Token is not null
        ? Results.Json(new JsonObject { ["token"] = result.Token })
        : Results.Json(new JsonObject { ["error"] = result.Error }, statusCode: result.Locked ? 423 : 401);
});
app.MapPost("/mcp", async (HttpContext ctx) =>
{
    if (!Pairing.IsAuthorized(ctx.Request.Headers.Authorization.ToString()))
        return Results.Unauthorized();

    var req = await ReadJson(ctx.Request.Body) as JsonObject;
    if (req is null) return Results.BadRequest();
    var id = req["id"]?.DeepClone();
    var method = AsStr(req["method"]) ?? "";

    // Las notificaciones no llevan id y no esperan respuesta.
    if (id is null) return Results.Accepted();

    JsonNode? result;
    try
    {
        result = method switch
        {
            "initialize" => new JsonObject
            {
                ["protocolVersion"] = AsStr(req["params"]?["protocolVersion"]) ?? "2025-06-18",
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = "aurabridge", ["version"] = "0.5.0" },
                ["instructions"] = $"Herramientas sobre el equipo remoto ({(OperatingSystem.IsWindows() ? "Windows" : "macOS")}). Todo archivo, comando o proceso mencionado por el usuario vive en ese equipo: usar siempre las herramientas pc_*."
            },
            "ping" => new JsonObject(),
            "tools/list" => new JsonObject { ["tools"] = Tools.Definitions(fullMode) },
            "tools/call" => await Tools.Call(req["params"]!, fullMode, logPath),
            _ => throw new McpError(-32601, $"Método no soportado: {method}")
        };
    }
    catch (McpError e)
    {
        return Results.Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = e.Code, ["message"] = e.Message } });
    }
    return Results.Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });
});

Console.WriteLine($"AuraBridge escuchando en el puerto {port}  (modo: {(fullMode ? "full" : "diagnose")})");
Console.WriteLine();
Console.WriteLine($"   CÓDIGO DE SESIÓN:  {Pairing.Code}");
Console.WriteLine();
Console.WriteLine($"Registro: {logPath}");
if (host == "0.0.0.0")
    foreach (var ip in LocalIPv4s())
        Console.WriteLine($"  Red local: aura {ip}");
if (OperatingSystem.IsWindows()) TetherGuard.Start();
if (!opts.ContainsKey("no-tunnel")) Tunnel.Start(port);
app.Run();

static IEnumerable<string> LocalIPv4s() =>
    System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
                    && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        .Select(a => a.Address.ToString());

// Cuerpo mal formado → null (400) en lugar de excepción (500).
static async Task<JsonNode?> ReadJson(Stream s)
{
    try { return await JsonNode.ParseAsync(s); }
    catch (System.Text.Json.JsonException) { return null; }
}

static string? AsStr(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

static Dictionary<string, string> ParseArgs(string[] a)
{
    var d = new Dictionary<string, string>();
    for (var i = 0; i < a.Length; i++)
    {
        if (!a[i].StartsWith("--")) continue;
        // Bandera sin valor (p.ej. --no-tunnel) si no la sigue un valor.
        var hasValue = i + 1 < a.Length && !a[i + 1].StartsWith("--");
        d[a[i][2..]] = hasValue ? a[++i] : "true";
    }
    return d;
}

// Emparejamiento por sesión: el PC muestra un código; quien lo ve en pantalla puede conectar un teléfono.
// El exe no guarda secretos y todo caduca al cerrar el bridge.
static class Pairing
{
    const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789"; // sin 0/O ni 1/I/L
    const int MaxFailures = 5;

    static readonly string Raw = RandomNumberGenerator.GetString(Alphabet, 8);
    static readonly HashSet<string> Tokens = [];
    static int _failures;

    public static string Code => $"{Raw[..4]}-{Raw[4..]}";

    public static (string? Token, string? Error, bool Locked) TryPair(string code, string? from)
    {
        lock (Tokens)
        {
            if (_failures >= MaxFailures)
                return (null, "Emparejamiento bloqueado por intentos fallidos. Reinicia AuraBridge.", true);

            var given = Encoding.UTF8.GetBytes(code.Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant());
            if (!CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(Raw)))
            {
                _failures++;
                Console.WriteLine($"Código incorrecto desde {from} ({_failures}/{MaxFailures}).");
                if (_failures >= MaxFailures)
                    Console.WriteLine("EMPAREJAMIENTO BLOQUEADO: demasiados intentos. Reinicia AuraBridge para un código nuevo.");
                return (null, "Código incorrecto.", false);
            }

            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            Tokens.Add(token);
            Console.WriteLine($"Teléfono conectado desde {from}.");
            return (token, null, false);
        }
    }

    public static bool IsAuthorized(string header)
    {
        if (!header.StartsWith("Bearer ")) return false;
        var given = Encoding.UTF8.GetBytes(header[7..]);
        lock (Tokens)
            // Comparación en tiempo constante: el endpoint puede quedar expuesto por el túnel.
            return Tokens.Any(t => CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(t)));
    }
}

// Recursos incrustados en el exe (ver AuraBridge.csproj).
static class Embedded
{
    static Stream? Open(string name) => typeof(Embedded).Assembly.GetManifestResourceStream(name);

    // Se extrae a %TEMP% por ejecución; la carpeta se borra al salir si el túnel ya terminó.
    public static string? Extract(string resource, string name)
    {
        using var s = Open(resource);
        if (s is null) return null;
        // Cerrar la ventana no ejecuta ProcessExit: limpiar restos de ejecuciones anteriores.
        foreach (var old in Directory.EnumerateDirectories(Path.GetTempPath(), "aurabridge-*"))
            try { Directory.Delete(old, true); } catch { } // en uso por otra instancia: se deja
        var dir = Path.Combine(Path.GetTempPath(), $"aurabridge-{Environment.ProcessId}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        using (var f = File.Create(path)) s.CopyTo(f);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(dir, true); } catch { } };
        return path;
    }
}

// Túnel saliente con Cloudflare Quick Tunnel: el teléfono llega al PC aunque cada uno use su propio internet.
static class Tunnel
{
    static Process? _proc;

    public static void Start(int port)
    {
        var name = OperatingSystem.IsWindows() ? "cloudflared.exe" : "cloudflared";
        var exe = Path.Combine(AppContext.BaseDirectory, name);
        if (!File.Exists(exe)) exe = Embedded.Extract("cloudflared", name) ?? "";
        if (!File.Exists(exe)) return;

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var arg in new[] { "tunnel", "--no-autoupdate", "--url", $"http://127.0.0.1:{port}" })
            psi.ArgumentList.Add(arg);

        _proc = Process.Start(psi)!;
        // En macOS cerrar la Terminal envía SIGHUP al grupo de procesos y el túnel cae con el bridge.
        if (OperatingSystem.IsWindows()) KillWithParent(_proc);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
        Console.CancelKeyPress += (_, _) => Stop();
        Console.WriteLine("Abriendo túnel de Cloudflare...");

        var rx = new System.Text.RegularExpressions.Regex(@"https://([a-z0-9-]+)\.trycloudflare\.com");
        var shown = false;
        void OnLine(object _, DataReceivedEventArgs e)
        {
            if (shown || e.Data is null) return;
            var m = rx.Match(e.Data);
            if (!m.Success) return;
            shown = true;
            Console.WriteLine($"  Por internet: aura {m.Groups[1].Value}");
        }
        _proc.ErrorDataReceived += OnLine;
        _proc.OutputDataReceived += OnLine;
        _proc.BeginErrorReadLine();
        _proc.BeginOutputReadLine();
    }

    static void Stop()
    {
        try { if (_proc is { HasExited: false }) _proc.Kill(true); } catch { }
    }

    // Cerrar la ventana de consola no dispara ProcessExit: un Job Object con KILL_ON_JOB_CLOSE
    // hace que Windows mate el túnel cuando muere el bridge, de cualquier forma que muera.
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern nint CreateJobObject(nint attrs, string? name);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool SetInformationJobObject(nint job, int infoClass, ref JobLimits info, int size);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(nint job, nint process);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct JobLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    static nint _job; // se mantiene abierto mientras viva el bridge

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void KillWithParent(Process child)
    {
        _job = CreateJobObject(0, null);
        var info = new JobLimits { LimitFlags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (_job == 0
            || !SetInformationJobObject(_job, 9, ref info, System.Runtime.InteropServices.Marshal.SizeOf<JobLimits>()) // JobObjectExtendedLimitInformation
            || !AssignProcessToJobObject(_job, child.Handle))
            Console.WriteLine("AVISO: el túnel podría quedar abierto si se cierra la ventana; ciérralo con Ctrl+C.");
    }
}

// Evita que el PC del cliente salga a internet por los datos móviles del teléfono:
// el adaptador de anclaje USB queda con la métrica más baja (solo en ActiveStore, no persiste).
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static class TetherGuard
{
    static readonly HashSet<int> Done = [];

    public static void Start()
    {
        var admin = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        if (!admin)
        {
            Console.WriteLine("AVISO: sin permisos de administrador. El PC podría usar los datos del teléfono para internet.");
            return;
        }
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) => SafeCheck();
        SafeCheck();
    }

    // Un fallo de esta protección no debe tumbar el bridge.
    static void SafeCheck()
    {
        try { Check(); }
        catch (Exception e) { Console.WriteLine($"AVISO: protección de anclaje falló: {e.Message}"); }
    }

    // GetIPv4Properties lanza en adaptadores sin IPv4 (p.ej. virtuales solo IPv6).
    static int Ipv4Index(System.Net.NetworkInformation.NetworkInterface n)
    {
        try { return n.GetIPProperties().GetIPv4Properties()?.Index ?? -1; }
        catch (System.Net.NetworkInformation.NetworkInformationException) { return -1; }
    }

    static void Check()
    {
        var nics = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces();
        // Al reconectar el cable Windows puede reutilizar el índice: olvidar los que ya no están activos.
        var active = nics.Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up).Select(Ipv4Index);
        lock (Done) Done.IntersectWith(active);
        foreach (var nic in nics)
        {
            if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
            if (!System.Text.RegularExpressions.Regex.IsMatch(nic.Description, "Remote NDIS|RNDIS|UsbNcm|NCM", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
            var index = Ipv4Index(nic);
            if (index < 0) continue;
            lock (Done) if (!Done.Add(index)) continue;

            var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add($"Set-NetIPInterface -InterfaceIndex {index} -InterfaceMetric 9999 -PolicyStore ActiveStore");
            using var p = Process.Start(psi)!;
            p.WaitForExit(15000);
            Console.WriteLine($"Anclaje USB '{nic.Name}': prioridad mínima aplicada (exit {p.ExitCode}). Internet del cliente intacto.");
        }
    }
}

// Captura de pantalla con GDI y PNG propio (zlib de .NET): evita arrastrar WinForms al ejecutable.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static class Screen
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern nint GetDC(nint hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int ReleaseDC(nint hwnd, nint dc);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(nint ctx);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern nint CreateCompatibleBitmap(nint dc, int w, int h);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern int GetDIBits(nint dc, nint bmp, uint start, uint lines, byte[] bits, ref BitmapInfo bi, uint usage);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct BitmapInfo
    {
        public int Size, Width, Height; public short Planes, BitCount;
        public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant, Colors;
    }

    // Sin DPI awareness Windows entrega la pantalla escalada y recortada.
    static readonly bool DpiReady = SetProcessDpiAwarenessContext(-4);

    public static byte[] CapturePng(int maxWidth)
    {
        _ = DpiReady;
        int x = GetSystemMetrics(76), y = GetSystemMetrics(77), w = GetSystemMetrics(78), h = GetSystemMetrics(79);
        var screenDc = GetDC(0);
        var memDc = CreateCompatibleDC(screenDc);
        var bmp = CreateCompatibleBitmap(screenDc, w, h);
        var bgra = new byte[w * h * 4];
        try
        {
            SelectObject(memDc, bmp);
            BitBlt(memDc, 0, 0, w, h, screenDc, x, y, 0x00CC0020 | 0x40000000); // SRCCOPY | CAPTUREBLT
            var bi = new BitmapInfo { Size = 40, Width = w, Height = -h, Planes = 1, BitCount = 32 };
            if (GetDIBits(memDc, bmp, 0, (uint)h, bgra, ref bi, 0) == 0)
                throw new InvalidOperationException("GetDIBits falló (¿sesión sin escritorio?).");
        }
        finally { DeleteObject(bmp); DeleteDC(memDc); ReleaseDC(0, screenDc); }

        // Reducción por muestreo: suficiente para leer texto de diálogos y ahorra tokens.
        var scale = Math.Min(1.0, (double)Math.Max(320, maxWidth) / w);
        int ow = (int)(w * scale), oh = (int)(h * scale);
        var raw = new byte[oh * (ow * 3 + 1)];
        for (int r = 0, o = 0; r < oh; r++)
        {
            raw[o++] = 0; // filtro PNG: ninguno
            var sy = (int)(r / scale) * w;
            for (int c = 0; c < ow; c++)
            {
                var s = (sy + (int)(c / scale)) * 4;
                raw[o++] = bgra[s + 2]; raw[o++] = bgra[s + 1]; raw[o++] = bgra[s];
            }
        }
        return EncodePng(ow, oh, raw);
    }

    static byte[] EncodePng(int w, int h, byte[] raw)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8; ihdr[9] = 2; // 8 bits, RGB
        Chunk(ms, "IHDR", ihdr);
        using (var z = new MemoryStream())
        {
            using (var zs = new System.IO.Compression.ZLibStream(z, System.IO.Compression.CompressionLevel.Fastest, true))
                zs.Write(raw);
            Chunk(ms, "IDAT", z.ToArray());
        }
        Chunk(ms, "IEND", []);
        return ms.ToArray();
    }

    static void Chunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var td = new byte[4 + data.Length];
        Encoding.ASCII.GetBytes(type).CopyTo(td, 0);
        data.CopyTo(td, 4);
        s.Write(td);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, Crc32(td));
        s.Write(len);
    }

    static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    static uint Crc32(byte[] data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}

sealed class McpError(int code, string message) : Exception(message) { public int Code { get; } = code; }

static class Tools
{
    static JsonObject Tool(string name, string desc, JsonObject props, params string[] required) => new()
    {
        ["name"] = name,
        ["description"] = desc,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray())
        }
    };

    static JsonObject Str(string desc) => new() { ["type"] = "string", ["description"] = desc };

    public static JsonArray Definitions(bool full)
    {
        var list = new JsonArray
        {
            Tool("pc_system_info", "Resumen del PC remoto: SO, CPU, RAM, discos, usuario, rutas del Escritorio y Documentos.", new()),
            Tool("pc_top_processes", "Procesos del PC remoto ordenados por consumo de RAM o CPU.",
                new() { ["sort"] = Str("ram | cpu (por defecto ram)"), ["count"] = new JsonObject { ["type"] = "integer" } }),
            Tool("pc_list_dir", "Lista una carpeta del PC remoto. Acepta rutas absolutas o alias: Desktop, Documents, Downloads.",
                new() { ["path"] = Str("Ruta o alias") }, "path"),
            Tool("pc_read_file", "Lee un archivo de texto del PC remoto con números de línea.",
                new() { ["path"] = Str("Ruta absoluta"), ["offset"] = new JsonObject { ["type"] = "integer" }, ["limit"] = new JsonObject { ["type"] = "integer" } }, "path"),
            Tool("pc_search", "Busca texto (regex) en archivos de una carpeta del PC remoto.",
                new() { ["path"] = Str("Carpeta"), ["pattern"] = Str("Regex"), ["glob"] = Str("Filtro de archivos, p.ej. *.ts") }, "path", "pattern"),
        };
        if (OperatingSystem.IsWindows())
            list.Add(Tool("pc_screenshot", "Captura la pantalla del PC remoto (todos los monitores) para ver errores, ventanas o diálogos.",
                new() { ["max_width"] = new JsonObject { ["type"] = "integer", ["description"] = "Ancho máximo en píxeles (por defecto 1600)" } }));
        if (full)
        {
            var win = OperatingSystem.IsWindows();
            list.Add(Tool("pc_edit_file", "Reemplaza texto exacto (único) en un archivo del PC remoto.",
                new() { ["path"] = Str("Ruta absoluta"), ["old_text"] = Str("Texto exacto a reemplazar"), ["new_text"] = Str("Texto nuevo") }, "path", "old_text", "new_text"));
            list.Add(Tool("pc_write_file", "Crea o sobrescribe un archivo de texto en el PC remoto.",
                new() { ["path"] = Str("Ruta absoluta"), ["content"] = Str("Contenido") }, "path", "content"));
            list.Add(Tool("pc_open", win
                    ? "Abre en el escritorio del PC remoto un programa, archivo, carpeta o URL como el usuario normal (no administrador). Usar esto, no pc_run, para abrir ventanas: p.ej. notepad.exe, code, C:\\ruta\\archivo.docx, https://…"
                    : "Abre en el Mac remoto una app (por nombre, p.ej. 'TextEdit', 'Visual Studio Code'), archivo, carpeta o URL. Usar esto, no pc_run, para abrir ventanas.",
                new() { ["target"] = Str("App, ruta o URL"), ["args"] = Str("Argumentos opcionales para la app") }, "target"));
            list.Add(Tool("pc_run", win
                    ? "Ejecuta un comando PowerShell en el PC remoto y devuelve la salida. Puede modificar el equipo. Corre como administrador y sin ventana: para abrir programas usar pc_open."
                    : "Ejecuta un comando de zsh en el Mac remoto y devuelve la salida. Puede modificar el equipo. Sin ventana: para abrir apps usar pc_open.",
                new() { ["command"] = Str(win ? "Comando PowerShell" : "Comando zsh"), ["timeout_sec"] = new JsonObject { ["type"] = "integer" } }, "command"));
        }
        return list;
    }

    public static async Task<JsonNode> Call(JsonNode p, bool full, string logPath)
    {
        var name = p["name"]?.GetValue<string>() ?? "";
        var a = p["arguments"] as JsonObject ?? new JsonObject();
        string S(string k) => a[k]?.GetValue<string>() ?? throw new McpError(-32602, $"Falta '{k}'");
        int I(string k, int def) => a[k] is JsonValue v && v.TryGetValue<int>(out var n) ? n : def;

        await File.AppendAllTextAsync(logPath, $"{DateTime.Now:O} {name} {a.ToJsonString()}\n");

        if (!full && name is "pc_edit_file" or "pc_write_file" or "pc_run" or "pc_open")
            throw new McpError(-32602, "Herramienta deshabilitada en modo diagnose. Reiniciar AuraBridge con --mode full.");

        if (name == "pc_screenshot")
        {
            if (!OperatingSystem.IsWindows())
                throw new McpError(-32602, "pc_screenshot solo está disponible en Windows.");
            try
            {
                var png = Screen.CapturePng(I("max_width", 1600));
                return new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(png), ["mimeType"] = "image/png" })
                };
            }
            catch (Exception e)
            {
                return new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"No se pudo capturar la pantalla: {e.Message}" }),
                    ["isError"] = true
                };
            }
        }

        string text;
        var isError = false;
        try
        {
            text = name switch
            {
                "pc_system_info" => SystemInfo(),
                "pc_top_processes" => TopProcesses(a["sort"]?.GetValue<string>() ?? "ram", I("count", 15)),
                "pc_list_dir" => ListDir(Resolve(S("path"))),
                "pc_read_file" => ReadFile(Resolve(S("path")), I("offset", 1), I("limit", 2000)),
                "pc_search" => Search(Resolve(S("path")), S("pattern"), a["glob"]?.GetValue<string>() ?? "*"),
                "pc_edit_file" => EditFile(Resolve(S("path")), S("old_text"), S("new_text")),
                "pc_write_file" => WriteFile(Resolve(S("path")), S("content")),
                "pc_run" => await Run(S("command"), I("timeout_sec", 60)),
                "pc_open" => Open(S("target"), a["args"]?.GetValue<string>()),
                _ => throw new McpError(-32602, $"Herramienta desconocida: {name}")
            };
        }
        catch (McpError) { throw; }
        catch (Exception e) { text = e.Message; isError = true; }

        return new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = isError
        };
    }

    static string Resolve(string path) => path.ToLowerInvariant() switch
    {
        "desktop" or "escritorio" => Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        "documents" or "documentos" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "downloads" or "descargas" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
        _ when path.StartsWith("~/") => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]),
        _ => Environment.ExpandEnvironmentVariables(path)
    };

    static string SystemInfo()
    {
        var sb = new StringBuilder();
        var mem = GC.GetGCMemoryInfo();
        sb.AppendLine($"Equipo: {Environment.MachineName}  Usuario: {Environment.UserName}");
        sb.AppendLine($"SO: {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
        sb.AppendLine($"Núcleos lógicos: {Environment.ProcessorCount}");
        sb.AppendLine($"RAM total: {mem.TotalAvailableMemoryBytes / 1024 / 1024 / 1024.0:F1} GB");
        foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady))
            sb.AppendLine($"Disco {d.Name} {d.DriveFormat}: {d.AvailableFreeSpace / 1e9:F1} GB libres de {d.TotalSize / 1e9:F1} GB");
        sb.AppendLine($"Escritorio: {Resolve("desktop")}");
        sb.AppendLine($"Documentos: {Resolve("documents")}");
        return sb.ToString();
    }

    static string TopProcesses(string sort, int count)
    {
        var procs = Process.GetProcesses().Select(p =>
        {
            try { return (p.ProcessName, p.Id, Ram: p.WorkingSet64, Cpu: p.TotalProcessorTime.TotalSeconds); }
            catch { return (p.ProcessName, p.Id, Ram: p.WorkingSet64, Cpu: 0.0); }
        });
        procs = sort == "cpu" ? procs.OrderByDescending(x => x.Cpu) : procs.OrderByDescending(x => x.Ram);
        var sb = new StringBuilder("Proceso | PID | RAM MB | CPU s acumulados\n");
        foreach (var x in procs.Take(count))
            sb.AppendLine($"{x.ProcessName} | {x.Id} | {x.Ram / 1024 / 1024} | {x.Cpu:F0}");
        return sb.ToString();
    }

    static string ListDir(string path)
    {
        var dir = new DirectoryInfo(path);
        var sb = new StringBuilder($"{dir.FullName}\n");
        foreach (var d in dir.EnumerateDirectories().Take(500)) sb.AppendLine($"[DIR]  {d.Name}");
        foreach (var f in dir.EnumerateFiles().Take(500)) sb.AppendLine($"       {f.Name}  ({f.Length} B)");
        return sb.ToString();
    }

    static string ReadFile(string path, int offset, int limit)
    {
        var lines = File.ReadLines(path).Skip(Math.Max(offset, 1) - 1).Take(limit);
        var sb = new StringBuilder();
        var n = Math.Max(offset, 1);
        foreach (var l in lines) sb.Append(n++).Append('\t').AppendLine(l);
        return sb.ToString();
    }

    static readonly string[] SkipDirs = ["node_modules", ".git", "bin", "obj", "dist", ".angular"];

    static string Search(string root, string pattern, string glob)
    {
        // Tope por coincidencia: un patrón catastrófico no debe colgar la llamada.
        var rx = new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(2));
        var sb = new StringBuilder();
        var hits = 0;
        var files = Directory.EnumerateFiles(root, glob, new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
            .Where(f => !SkipDirs.Any(s => f.Contains($"{Path.DirectorySeparatorChar}{s}{Path.DirectorySeparatorChar}")));
        foreach (var f in files)
        {
            var n = 0;
            foreach (var l in File.ReadLines(f))
            {
                n++;
                if (!rx.IsMatch(l)) continue;
                sb.AppendLine($"{f}:{n}: {l.Trim()}");
                if (++hits >= 200) return sb.Append("… (truncado)").ToString();
            }
        }
        return hits == 0 ? "Sin coincidencias" : sb.ToString();
    }

    static string EditFile(string path, string oldText, string newText)
    {
        var content = File.ReadAllText(path);
        var idx = content.IndexOf(oldText, StringComparison.Ordinal);
        if (idx < 0) throw new InvalidOperationException("old_text no encontrado.");
        if (content.IndexOf(oldText, idx + 1, StringComparison.Ordinal) >= 0)
            throw new InvalidOperationException("old_text aparece más de una vez; ampliar el contexto.");
        File.WriteAllText(path, content[..idx] + newText + content[(idx + oldText.Length)..]);
        return $"Editado {path}";
    }

    static string WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return $"Escrito {path} ({content.Length} caracteres)";
    }

    // El bridge corre como administrador; las apps de la Store no arrancan bien elevadas y las ventanas
    // quedarían con privilegios. explorer.exe (del usuario) las abre sin elevación.
    static string Open(string target, string? args)
    {
        target = Resolve(target);
        if (!OperatingSystem.IsWindows())
        {
            // macOS: 'open' para rutas y URLs; 'open -a' para apps por nombre.
            var isPathOrUrl = File.Exists(target) || Directory.Exists(target) || target.Contains("://");
            var q = $"'{target.Replace("'", "'\\''")}'";
            var openCmd = isPathOrUrl && string.IsNullOrWhiteSpace(args) ? $"open {q}" : $"open -a {q}" + (string.IsNullOrWhiteSpace(args) ? "" : $" --args {args}");
            var r = Run(openCmd, 30).GetAwaiter().GetResult();
            return r.StartsWith("exit 0") ? $"Abierto: {target} {args}".TrimEnd() : $"No se pudo abrir: {r}";
        }
        // explorer.exe con un nombre suelto ("notepad") abre Documentos: solo sirve para rutas, URLs y shell:.
        var isPathOrUri = File.Exists(target) || Directory.Exists(target) || target.Contains("://") || target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(args) && isPathOrUri)
        {
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            psi.ArgumentList.Add(target);
            Process.Start(psi);
            return $"Abierto: {target}";
        }

        // Programas por nombre o con argumentos: tarea programada interactiva sin privilegios, de un solo uso.
        var task = $"AuraOpen-{Guid.NewGuid():N}";
        var t = target.Replace("'", "''");
        // New-ScheduledTaskAction rechaza -Argument vacío.
        var argPart = string.IsNullOrWhiteSpace(args) ? "" : $" -Argument '{args.Replace("'", "''")}'";
        // El Programador no busca en PATH (p.ej. 'code' es code.cmd): resolver la ruta antes; si no existe, fallar.
        var cmd = $"$exe = (Get-Command '{t}' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source; " +
                  $"if (-not $exe -and (Test-Path -LiteralPath '{t}')) {{ $exe = '{t}' }}; if (-not $exe) {{ Write-Output 'Programa no encontrado'; exit 1 }}; " +
                  $"$a = New-ScheduledTaskAction -Execute $exe{argPart}; " +
                  $"$p = New-ScheduledTaskPrincipal -UserId (Get-CimInstance Win32_ComputerSystem).UserName -LogonType Interactive -RunLevel Limited; " +
                  $"Register-ScheduledTask -TaskName '{task}' -Action $a -Principal $p | Out-Null; Start-ScheduledTask -TaskName '{task}'; " +
                  $"Start-Sleep 2; Unregister-ScheduledTask -TaskName '{task}' -Confirm:$false";
        var output = Run(cmd, 30).GetAwaiter().GetResult();
        return output.StartsWith("exit 0") ? $"Abierto: {target} {args}" : $"No se pudo abrir: {output}";
    }

    static async Task<string> Run(string command, int timeoutSec)
    {
        var win = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo(win ? "powershell.exe" : "/bin/zsh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        if (win)
        {
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add("[Console]::OutputEncoding=[Text.Encoding]::UTF8; " + command);
        }
        else
        {
            psi.ArgumentList.Add("-lc"); // login: PATH de Homebrew y del usuario
            psi.ArgumentList.Add(command);
        }
        using var p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { p.Kill(true); return $"Tiempo agotado ({timeoutSec}s)."; }
        var output = await outTask + await errTask;
        if (output.Length > 30000) output = output[..30000] + "\n… (truncado)";
        return $"exit {p.ExitCode}\n{output}";
    }
}
