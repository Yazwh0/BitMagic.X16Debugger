using BitMagic.X16Debugger;
using BitMagic.X16Debugger.Builder;
using BitMagic.X16Debugger.LSP;
using BitMagic.X16Emulator;
using CommandLine;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Thread = System.Threading.Thread;

namespace X16D;

static class Program
{

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    static extern bool SetDllDirectory(string lpPathName);

    internal class Options
    {
        //[Option("debug", Default = false, Required = false)]
        //public bool Debug { get; set; }

        //[Option("nodebug", Default = false, Required = false)]
        //public bool NoDebug { get; set; }

        [Option("dapport", Default = 0, Required = false)]
        public int DapServerPort { get; set; }

        [Option("lspport", Default = 2564, Required = false)]
        public int LspServerPort { get; set; }

        // View/amend-only DAP port: connections here never own a session, they only attach to
        // whatever session the --dapport connection currently has live. 0 = disabled.
        [Option("queryport", Default = 0, Required = false)]
        public int QueryServerPort { get; set; }

        [Option("stepOnEnter", Default = false, Required = false)]
        public bool StepOnEnter { get; set; }

        [Option("officialEmulator", Default = "", Required = false)]
        public string OfficialEmulatorLocation { get; set; } = "";

        [Option("runInOfficialEmulator", Default = false, Required = false)]
        public bool RunInOfficialEmulator { get; set; }

        [Option("officialEmulatorParameters", Default = "", Required = false)]
        public string OfficialEmulatorParameters { get; set; } = "";

        [Option("headless", Default = false, Required = false, HelpText = "Run without the emulator window, eg for tests. The emulator still runs and renders, it just isn't shown.")]
        public bool Headless { get; set; }

        [Option("buildOnly", Default = false, Required = false)]
        public bool BuildOnly { get; set; }

        [Option("buildTarget", Default = "", Required = false)]
        public string BuildTarget { get; set; } = "";

        [Option("buildFolder", Default = "", Required = false)]
        public string BuildFolder { get; set; } = "";

        // Where the compiled output (.prg etc) is written (X16DebugProject.OutputFolder). Only
        // meaningful to set explicitly when buildTarget is a bare source file rather than a .json
        // project - a project file can already carry its own "outputFolder"; this overrides it
        // either way.
        [Option("outputFolder", Default = "", Required = false)]
        public string OutputFolder { get; set; } = "";

        // Where the template engine writes its intermediate compiled-C#/generated-bmasm artifacts
        // (CompileOptions.BinFolder) - not the compiled program itself, see outputFolder for that.
        // Overrides a .json project's own compileOptions.binFolder too, if given.
        [Option("binFolder", Default = "", Required = false)]
        public string BinFolder { get; set; } = "";
    }

    private const string RomEnvironmentVariable = "BITMAGIC_ROM";

    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Console.Error.WriteLine($"[X16D] FATAL unhandled exception: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Console.Error.WriteLine($"[X16D] Unobserved task exception: {e.Exception}");
            e.SetObserved();
        };

        ParserResult<Options>? argumentsResult = null;
        try
        {
            argumentsResult = Parser.Default.ParseArguments<Options>(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Error processing arguments:");
            Console.Error.WriteLine(ex.Message);
        }

        var options = argumentsResult?.Value ?? new Options() { DapServerPort = 2563 };

        // Run over stdin/stdout, stdout carries the DAP messages, so anything else written to the console (logging,
        // the window closing) goes to stderr rather than in among them. X16Debug writes to the raw stdout stream.
        if (!options.BuildOnly && options.DapServerPort == 0)
            Console.SetOut(Console.Error);

        Console.WriteLine("BitMagic - X16D");

        var rom = "rom.bin";

        if (!File.Exists(rom))
        {
            var env = Environment.GetEnvironmentVariable(RomEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(env))
            {
                rom = env;

                if (!File.Exists(rom))
                {
                    rom = Path.Combine(env, "rom.bin");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(options.OfficialEmulatorLocation))
        {
            if (Directory.Exists(options.OfficialEmulatorLocation))
                Console.WriteLine($"Emulator: {options.OfficialEmulatorLocation}");
            else
                Console.WriteLine($"Emulator does not exist: {options.OfficialEmulatorLocation}");
        }

        if (!File.Exists("EmulatorCore.dll") && !File.Exists("EmulatorCore.so"))
        {
            Console.WriteLine($"Cannot find EmulatorCode.dll or .so in cwd '{Directory.GetCurrentDirectory()}'");
            var newLocation = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (newLocation == null)
            {
                Console.WriteLine("Path for current executable is null!");
                return 1;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Console.WriteLine($"Calling SetDllDirectory with '{newLocation}'");
                SetDllDirectory(newLocation);
            }
        }

        if (options.BuildOnly)
        {
            if (string.IsNullOrEmpty(options.BuildFolder))
            {
                Console.Error.WriteLine("BuildFolder cannot be empty if BuildOnly is set.");
                return 100;
            }
            if (string.IsNullOrEmpty(options.BuildTarget))
            {
                Console.Error.WriteLine("BuildTarget cannot be empty if BuildOnly is set.");
                return 101;
            }

            if (!File.Exists(options.BuildTarget))
            {
                Console.Error.WriteLine($"BuildTarget '{options.BuildTarget}' does not exist.");
                return 102;
            }

            try
            {
                var logger = new ConsoleLogger();

                // Same branch HandleLaunchRequest uses for its "program" argument: a .json project
                // file is loaded as one, anything else (a bare .bmasm/.asm file) is compiled directly
                // with no project wrapper needed.
                X16DebugProject debugProject;
                if (string.Equals(Path.GetExtension(options.BuildTarget), ".json", StringComparison.OrdinalIgnoreCase))
                {
                    DebugProjectFileConverter.SetLogger(logger);
                    debugProject = X16DebugProject.Load(options.BuildTarget, options.BuildFolder);
                }
                else
                {
                    debugProject = new X16DebugProject { SourceOnly = true, Source = options.BuildTarget, BasePath = options.BuildFolder };
                }

                if (!string.IsNullOrWhiteSpace(options.OutputFolder))
                    debugProject.OutputFolder = options.OutputFolder;

                debugProject.CompileOptions ??= new BitMagic.Compiler.CompileOptions();

                if (!string.IsNullOrWhiteSpace(options.BinFolder))
                    debugProject.CompileOptions.BinFolder = options.BinFolder;
                else if (string.IsNullOrWhiteSpace(debugProject.CompileOptions.BinFolder))
                    // Same default HandleLaunchRequest applies: CompileOptions.BinFolder defaults
                    // to "" (not "bin"), and an empty BasePath + empty BinFolder makes
                    // AsTemplateOptions call Path.GetFullPath("") further down, which throws.
                    debugProject.CompileOptions.BinFolder = "bin";

                var success = ProjectBuilderFactory.TryBuild(debugProject, options.BuildFolder, logger, out _);

                return success ? 0 : 1;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"ERROR: {e.Message}");
                return 1;
            }
        }

        Func<EmulatorOptions?, Emulator> getEmulator = (options) =>
        {
            var emulator = new Emulator(options);

            emulator.FrameControl = FrameControl.Synced;
            emulator.Stepping = true;

            return emulator;
        };

        X16Debug.Headless = options.Headless;

        try
        {
            if (options.DapServerPort != 0)
                RunAsServer(getEmulator, options.DapServerPort, options.LspServerPort, options.QueryServerPort, rom, options.OfficialEmulatorLocation, options.RunInOfficialEmulator, options.OfficialEmulatorParameters);
            else
            {
                Console.WriteLine(@"Running using stdin\stdout.");

                var debugger = new X16Debug(getEmulator, Console.OpenStandardInput(), Console.OpenStandardOutput(), rom, options.OfficialEmulatorLocation, options.RunInOfficialEmulator, options.OfficialEmulatorParameters);
                try
                {
                    debugger.Logger.LogLine("Starting");
                    debugger.Run();

                    // stdin closed: the client has gone, perhaps without a disconnect (eg X16M
                    // killed). Stop the session so its threads don't keep X16D running.
                    debugger.EndSessionIfActive();
                    debugger.Logger.LogLine("Finished. (Normally)");
                }
                catch (Exception e)
                {
                    debugger.Logger.LogError(e.Message);
                    debugger.Logger.LogLine("Finished. (Error)");

                    throw;
                }
            }
        }
        catch (Exception e)
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), $"bitmagic_crash_{DateTime.Now:yyyyMMdd_HHmmss}.txt"),
                e.Message + Environment.NewLine + e.StackTrace);

            // Environment.Exit rather than return: a wedged emulator or window thread is a
            // foreground thread and would otherwise keep the process alive with no client.
            Environment.Exit(1);
            return 1;
        }

        Console.WriteLine("Exiting.");
        Environment.Exit(0);
        return 0;
    }

    private const int ListenFailedExitCode = 103;

    /// <summary>
    /// Listens on a local port. If the port is taken, eg by another X16D, says so and exits, rather
    /// than leave an unhandled exception on a listener thread.
    /// </summary>
    private static TcpListener StartListener(string name, int port)
    {
        var listener = new TcpListener(IPAddress.Parse("127.0.0.1"), port);

        try
        {
            listener.Start();
        }
        catch (SocketException e)
        {
            Console.Error.WriteLine(e.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? $"[X16D] Cannot listen for {name} on port {port}: the port is already in use, probably by another X16D. Exiting."
                : $"[X16D] Cannot listen for {name} on port {port}: {e.Message} Exiting.");
            Environment.Exit(ListenFailedExitCode);
        }

        return listener;
    }

    private static void RunAsServer(Func<EmulatorOptions?, Emulator> getEmulator, int dapPort, int lspPort, int queryPort, string rom, string emulatorLocation, bool runInEmulatorLocation, string officialEmulatorParameters)
    {
        Console.WriteLine($"DAP Listening on port {dapPort}.");
        Console.WriteLine($"LSP Listening on port {lspPort}.");

        // Seed this up front rather than let the first X16Debug create it lazily: a --queryport
        // connection must never be the one to create it (see X16Debug's attachOnly ctor param),
        // so it needs to already exist by the time any connection - dapport or queryport - arrives.
        X16Debug.EnsureServiceManagerInitialized(getEmulator, new ConsoleLogger());

        var listenThread = new Thread(() =>
        {
            var listener = StartListener("DAP", dapPort);

            while (true)
            {
                var clientSocket = listener.AcceptSocket();

                var clientThread = new Thread(() =>
                {
                    Console.WriteLine("DAP Accepted connection");

                    using var inputStream = new NetworkStream(clientSocket, ownsSocket: true);
                    try
                    {
                        var logger = new ConsoleLogger();
                        var debugger = new X16Debug(getEmulator, inputStream, inputStream, rom, emulatorLocation, runInEmulatorLocation, officialEmulatorParameters, logger);
                        logger.AddSecondaryLogger(new DebugLogger(debugger));

                        debugger.Protocol.DispatcherError += (sender, e) =>
                        {
                            Console.Error.WriteLine(e.Exception.Message);
                        };
                        debugger.Run();
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[X16D] DAP session faulted: {ex}");
                    }
                    finally
                    {
                        try { clientSocket.Close(); } catch { }
                        Console.WriteLine("DAP Connection closed");
                    }
                });

                clientThread.Name = "DebugServer connection thread";
                clientThread.Start();
            }
        });

        Thread lspListenThread = new Thread(() =>
        {
            var listener = StartListener("LSP", lspPort);

            while (true)
            {
                Socket? clientSocket = null;
                try
                {
                    clientSocket = listener.AcceptSocket();
                    using var stream = new NetworkStream(clientSocket, ownsSocket: true);

                    // One LSP session at a time (VSCode opens exactly one). Block this
                    // thread until the session ends so the catch below sees startup /
                    // pipeline / WaitForExit faults instead of them vanishing as an
                    // unobserved Task.
                    var lspServer = new LspServer(stream, stream);
                    lspServer.Run().GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[X16D] LSP session faulted: {ex}");
                }
                finally
                {
                    // Closing the socket is the signal vscode-languageclient needs to run
                    // its restart/reconnect logic. Without it a faulted session leaves a
                    // live-but-silent socket and the client waits forever.
                    try { clientSocket?.Close(); } catch { }
                    Console.WriteLine("LSP Connection closed");
                }

                if (clientSocket == null)
                    Thread.Sleep(1000); // AcceptSocket itself failed; don't hot-spin
            }
        });

        lspListenThread.Name = "LSP listener thread";
        lspListenThread.Start();

        if (queryPort != 0)
        {
            Console.WriteLine($"Query Listening on port {queryPort}.");

            var queryListenThread = new Thread(() =>
            {
                var listener = StartListener("queries", queryPort);

                while (true)
                {
                    var clientSocket = listener.AcceptSocket();

                    var clientThread = new Thread(() =>
                    {
                        Console.WriteLine("Query Accepted connection");

                        using var inputStream = new NetworkStream(clientSocket, ownsSocket: true);
                        try
                        {
                            var logger = new ConsoleLogger();
                            var debugger = new X16Debug(getEmulator, inputStream, inputStream, rom, emulatorLocation, runInEmulatorLocation, officialEmulatorParameters, logger, attachOnly: true);
                            logger.AddSecondaryLogger(new DebugLogger(debugger));

                            debugger.Protocol.DispatcherError += (sender, e) =>
                            {
                                Console.Error.WriteLine(e.Exception.Message);
                            };
                            debugger.Run();
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"[X16D] Query session faulted: {ex}");
                        }
                        finally
                        {
                            try { clientSocket.Close(); } catch { }
                            Console.WriteLine("Query Connection closed");
                        }
                    });

                    clientThread.Name = "QueryServer connection thread";
                    clientThread.Start();
                }
            });

            queryListenThread.Name = "QueryServer listener thread";
            queryListenThread.Start();
        }

        listenThread.Name = "DebugServer listener thread";
        listenThread.Start();
        listenThread.Join();
    }
}

public class StreamProxy
{
    public BlockingMemoryStream DapStream { get; } = new BlockingMemoryStream();
    public BlockingMemoryStream LspStream { get; } = new BlockingMemoryStream();

    private char[] Buffer = new char[1024 * 10];
    private readonly Encoding _encoding = Encoding.UTF8;

    public void Start(Stream Source)
    {
        using var reader = new StreamReader(Source, _encoding);
        using var dapWriter = new StreamWriter(DapStream);
        using var lspWriter = new StreamWriter(LspStream);

        string? line;

        ReadOnlySpan<char> span = Buffer;

        while (true)
        {
            int contentLength = 0;
            while (!string.IsNullOrEmpty(line = reader.ReadLine()))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    contentLength = int.Parse(line.Substring("Content-Length:".Length).Trim());
                }
            }

            if (contentLength == 0) continue;

            if (Buffer.Length < contentLength)
                Buffer = new char[contentLength];

            // Read content
            int totalRead = 0;
            while (totalRead < contentLength)
            {
                int read = reader.Read(Buffer, totalRead, contentLength - totalRead);
                if (read == 0) break; // End of stream
                totalRead += read;
            }

            string header = $"Content-Length: {contentLength}\r\n\r\n";
            byte[] headerBytes = _encoding.GetBytes(header);

            var test = span.ToString();

            DapStream.Write(headerBytes, 0, headerBytes.Length);
            DapStream.Write(_encoding.GetBytes(Buffer, 0, contentLength), 0, contentLength);
            DapStream.Flush();
        }

        DapStream.Flush();
        lspWriter.Flush();
    }
}

public class BlockingMemoryStream : Stream
{
    private readonly ConcurrentQueue<byte[]> _buffers = new();
    private readonly ManualResetEventSlim _dataReady = new(false);

    public void WriteData(byte[] data)
    {
        _buffers.Enqueue(data);
        _dataReady.Set();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        _dataReady.Wait(); // Block until data is available

        if (_buffers.TryDequeue(out var data))
        {
            int bytesToCopy = Math.Min(count, data.Length);
            Array.Copy(data, 0, buffer, offset, bytesToCopy);

            if (_buffers.IsEmpty)
                _dataReady.Reset();

            return bytesToCopy;
        }

        return 0;
    }

    // Required overrides (minimal implementation)
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count)
    {
        var data = new byte[count];
        Array.Copy(buffer, offset, data, 0, count);
        WriteData(data);
    }
}
