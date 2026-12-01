using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

using ModuleFast;

string source = "https://pwsh.gallery/index.json";
string? destination = null;
string? specFilePath = null;
List<string> specInputs = [];
bool update = false;
bool prerelease = false;
bool ci = false;
bool plan = false;
bool destinationOnly = false;
bool strictSemVer = false;
int timeout = 30;
int throttleLimit = Environment.ProcessorCount;
string ciLockFilePath = "requires.lock.json";
string? username = null;
string? password = null;
bool verbose = false;
bool debug = false;
ConsoleErrorAction errorAction = ConsoleErrorAction.Continue;

static bool IsOptionToken(string value) =>
  value.StartsWith('-') && value is not "-";

// Parse arguments
for (int i = 0; i < args.Length; i++)
{
  switch (args[i].ToLowerInvariant())
  {
    case "-source" or "--source":
      source = args[++i];
      break;
    case "-destination" or "--destination" or "-d":
      destination = args[++i];
      break;
    case "-path" or "--path" or "-p":
      specFilePath = args[++i];
      break;
    case "-spec" or "--spec":
      if (i + 1 >= args.Length || IsOptionToken(args[i + 1]))
      {
        Console.Error.WriteLine("Error: -spec requires at least one module specification value.");
        return 1;
      }

      // Accept a series of values after -spec until the next option token.
      while (i + 1 < args.Length && !IsOptionToken(args[i + 1]))
        specInputs.Add(args[++i]);
      break;
    case "-update" or "--update":
      update = true;
      break;
    case "-prerelease" or "--prerelease":
      prerelease = true;
      break;
    case "-ci" or "--ci":
      ci = true;
      break;
    case "-plan" or "--plan":
      plan = true;
      break;
    case "-destinationonly" or "--destinationonly":
      destinationOnly = true;
      break;
    case "-strictsemver" or "--strictsemver":
      strictSemVer = true;
      break;
    case "-timeout" or "--timeout":
      timeout = int.Parse(args[++i]);
      break;
    case "-throttlelimit" or "--throttlelimit":
      throttleLimit = int.Parse(args[++i]);
      break;
    case "-lockfilepath" or "--lockfilepath":
      ciLockFilePath = args[++i];
      break;
    case "-username" or "--username" or "-u":
      username = args[++i];
      break;
    case "-password" or "--password":
      password = args[++i];
      break;
    case "-erroraction" or "--erroraction" or "-ea":
      if (++i >= args.Length)
      {
        Console.Error.WriteLine("Error: -erroraction requires a value.");
        return 1;
      }
      if (!TryParseErrorAction(args[i], out errorAction))
      {
        Console.Error.WriteLine($"Error: Invalid -erroraction value '{args[i]}'. Valid values: Continue, SilentlyContinue, Ignore, Stop, Inquire.");
        return 1;
      }
      break;
    case "-verbose" or "--verbose" or "-v" or "-vb":
      verbose = true;
      break;
    case "-debug" or "--debug" or "-db":
      debug = true;
      break;
    case "-help" or "--help" or "-h" or "-?":
      PrintUsage();
      return 0;
    default:
      // Positional: if it exists on disk, treat as spec path; otherwise treat as inline module spec.
      if (File.Exists(args[i]) || Directory.Exists(args[i]))
        specFilePath ??= args[i];
      else
        specInputs.Add(args[i]);
      break;
  }
}

// Resolve destination
destination ??= PathHelper.GetPSDefaultModulePath(allUsers: false)
    ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "powershell", "Modules");

if (!Directory.Exists(destination))
  Directory.CreateDirectory(destination);

// Build credential if provided
NetworkCredential? credential = null;
if (username != null && password != null)
  credential = new NetworkCredential(username, password);

ConsoleCmdletInteraction interactor = new(errorAction, verbose, debug);

// Create HttpClient
HttpClient httpClient = ModuleFastClient.Create(credential, timeout);

using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout * 10));
CancellationToken ct = cts.Token;

// Collect specs
var specs = new HashSet<ModuleFastSpec>();

try
{
  if (specInputs.Count > 0)
  {
    foreach (string specInput in specInputs)
    {
      try
      {
        specs.Add(new ModuleFastSpec(specInput));
      }
      catch (Exception ex)
      {
        Console.Error.WriteLine($"Error: Invalid -spec value '{specInput}'. {ex.Message}");
        return 1;
      }
    }
  }

  if (specFilePath != null)
  {
    if (Directory.Exists(specFilePath))
    {
      foreach (string file in SpecFileReader.FindRequiredSpecFiles(specFilePath))
      {
        foreach (ModuleFastSpec spec in SpecFileReader.ConvertFromRequiredSpec(file, cmdlet: interactor))
          specs.Add(spec);
      }
    }
    else
    {
      foreach (ModuleFastSpec spec in SpecFileReader.ConvertFromRequiredSpec(specFilePath, cmdlet: interactor))
        specs.Add(spec);
    }
  }
  else
  {
    // Auto-detect spec files in current directory
    if (specInputs.Count == 0 && ci && File.Exists(ciLockFilePath))
    {
      Console.WriteLine($"Using lockfile: {ciLockFilePath}");
      foreach (ModuleFastSpec spec in SpecFileReader.ConvertFromRequiredSpec(ciLockFilePath, cmdlet: interactor))
        specs.Add(spec);
      update = false;
    }
    else if (specInputs.Count == 0)
    {
      IEnumerable<string> specFiles = SpecFileReader.FindRequiredSpecFiles(Environment.CurrentDirectory);
      foreach (string file in specFiles)
      {
        Console.WriteLine($"Found specfile: {file}");
        foreach (ModuleFastSpec spec in SpecFileReader.ConvertFromRequiredSpec(file, cmdlet: interactor))
          specs.Add(spec);
      }
    }
  }
}
catch (Exception ex)
{
  return PrintTerminatingError(ex);
}

if (specs.Count == 0)
{
  Console.Error.WriteLine("Error: No module specifications found.");
  return 1;
}

if (update) ModuleFastCache.Instance.Clear();

// Plan
Console.WriteLine($"Planning installation of {specs.Count} module specification(s)...");

string[] modulePaths = destinationOnly
    ? [destination]
    : Environment.GetEnvironmentVariable("PSModulePath")
        ?.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries) ?? [];

var planner = new ModuleFastPlanner(source);
HashSet<ModuleFastInfo> planSet;
try
{
  planSet = await planner.GetPlan(specs, modulePaths, update, prerelease, strictSemVer, destinationOnly, ct, interactor);
}
catch (Exception ex)
{
  return PrintTerminatingError(ex);
}
ModuleFastInfo[] installPlan = planSet.ToArray();

if (installPlan.Length == 0)
{
  Console.WriteLine("All module specifications are already satisfied.");
  return 0;
}

if (plan)
{
  Console.WriteLine($"Plan: {installPlan.Length} module(s) to install:");
  foreach (ModuleFastInfo? info in installPlan)
    Console.WriteLine($"  {info.Name} {info.ModuleVersion}");
  return 0;
}

// Install
Console.WriteLine($"Installing {installPlan.Length} module(s) to {destination}...");
ModuleFastInstaller installer = new ModuleFastInstaller(source);
List<ModuleFastInfo> installed;
try
{
  installed = await installer.InstallModules(installPlan, destination, update, ct, interactor, maxConcurrency: throttleLimit);
}
catch (Exception ex)
{
  return PrintTerminatingError(ex);
}

Console.WriteLine($"Installed {installed.Count} module(s).");

if (ci)
{
  var lockFile = new Dictionary<string, string>();
  foreach (ModuleFastInfo? m in installPlan)
    lockFile[m.Name] = m.ModuleVersion.ToString();

  string json = JsonSerializer.Serialize(lockFile, ConsoleJsonContext.Default.DictionaryStringString);
  File.WriteAllText(ciLockFilePath, json);
  Console.WriteLine($"Lockfile written to {ciLockFilePath}");
}

return 0;

static void PrintUsage()
{
  Console.WriteLine("""
    modulefast - Fast PowerShell module installer

    Usage: modulefast [options] [path]

    Options:
      -path, -p <path>          Path to spec file or directory
      -spec <spec...>           One or more inline module specs (e.g. Az Az<6.0.0)
      -destination, -d <path>   Module install destination
      -source <url>             NuGet v3 source URL
      -update                   Force update check (ignore cache)
      -prerelease               Include prerelease versions
      -ci                       CI mode (use/write lockfile)
      -plan                     Show plan without installing
      -destinationonly           Only check destination for existing modules
      -strictsemver             Use strict SemVer matching
      -timeout <seconds>        HTTP timeout (default: 30)
      -throttlelimit <n>        Max concurrent downloads
      -lockfilepath <path>      CI lockfile path (default: requires.lock.json)
      -username, -u <user>      Credential username
      -password <pass>          Credential password
      -erroraction, -ea <action>
                                Continue, SilentlyContinue, Ignore, Stop, or Inquire
      -verbose, -v, -vb         Show verbose messages
      -debug, -db               Show debug messages
      -help, -h                 Show this help
    """);
}

static int PrintTerminatingError(Exception ex)
{
  Console.Error.WriteLine($"Error: {ex.Message}");
  return 1;
}

static bool TryParseErrorAction(string value, out ConsoleErrorAction errorAction)
{
  switch (value.ToLowerInvariant())
  {
    case "continue":
      errorAction = ConsoleErrorAction.Continue;
      return true;
    case "silentlycontinue":
      errorAction = ConsoleErrorAction.SilentlyContinue;
      return true;
    case "ignore":
      errorAction = ConsoleErrorAction.Ignore;
      return true;
    case "stop":
      errorAction = ConsoleErrorAction.Stop;
      return true;
    case "inquire":
      errorAction = ConsoleErrorAction.Inquire;
      return true;
    default:
      errorAction = default;
      return false;
  }
}

enum ConsoleErrorAction
{
  Continue,
  SilentlyContinue,
  Ignore,
  Stop,
  Inquire
}

sealed class ConsoleCmdletInteraction(
  ConsoleErrorAction errorAction,
  bool verbose,
  bool debug) : CmdletInteraction
{
  public string? HostName => "ConsoleHost";

  public Task<bool> Confirm(string target, string action) => Task.FromResult(true);

  public object? GetVariable(string name) => null;

  public void Debug(string message)
  {
    if (debug)
      Console.WriteLine($"DEBUG: {message}");
  }

  public void Verbose(string message)
  {
    if (verbose)
      Console.WriteLine($"VERBOSE: {message}");
  }

  public void Warning(string message)
  {
    switch (errorAction)
    {
      case ConsoleErrorAction.Continue:
        Console.Error.WriteLine($"Warning: {message}");
        break;
      case ConsoleErrorAction.SilentlyContinue:
      case ConsoleErrorAction.Ignore:
        break;
      case ConsoleErrorAction.Stop:
        throw new InvalidOperationException(message);
      case ConsoleErrorAction.Inquire:
        Console.Error.Write($"Warning: {message} Continue? [Y/N] ");
        string? response = Console.ReadLine();
        if (!string.Equals(response?.Trim(), "Y", StringComparison.OrdinalIgnoreCase))
          throw new InvalidOperationException(message);
        break;
    }
  }

  public void Info(string message, string[]? tags = null) =>
    Console.WriteLine(message);
}

[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class ConsoleJsonContext : JsonSerializerContext { }