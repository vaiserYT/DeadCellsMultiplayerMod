using System.Diagnostics;
using DeadCellsMultiplayerMod.LocalCoop;

// Optional standalone mode. The in-game menu never needs this executable.
try
{
    var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (int i = 0; i < args.Length; i++)
    {
        string key = args[i].TrimStart('-').ToLowerInvariant();
        if (key is "testharness" or "menuhostonly" or "prepareonly") options.Add(key, "");
        else if (key is "controls" or "layout" or "run" or "gameroot" or "modroot" or "profileroot" or "player1name" or "player2name"
                 && i + 1 < args.Length) options.Add(key, args[++i]);
        else throw new ArgumentException($"Invalid or incomplete option {args[i]}");
    }
    string Pick(string key, string prompt, params string[] choices)
    {
        if (args.Length == 0)
        {
            Console.WriteLine(prompt);
            int index = Console.ReadKey(true).KeyChar - '1';
            if ((uint)index < choices.Length) return choices[index];
        }
        else
        {
            string value = options.GetValueOrDefault(key, choices[0]).ToLowerInvariant();
            if (choices.Contains(value)) return value;
        }
        throw new ArgumentException($"Invalid {key}. Expected {string.Join(", ", choices)}.");
    }

    Console.WriteLine("Dead Cells - Local co-op");
    string controls = Pick("controls", "1. Shared keyboard   2. Keyboard and controller   3. Two controllers", "keyboard", "mixed", "pads");
    string layout = Pick("layout", "1. One window   2. Two monitors   3. Separate windows", "single", "monitors", "split");
    string run = Pick("run", "1. Choose in lobby   2. Continue   3. New run (replaces current run)", "lobby", "continue", "new");
    bool menu = options.ContainsKey("menuhostonly"), test = options.ContainsKey("testharness");
    if (menu && !test) throw new ArgumentException("Menu host requires -TestHarness.");
    string mod = Path.GetFullPath(options.GetValueOrDefault("modroot", AppContext.BaseDirectory));
    string game = Path.GetFullPath(options.GetValueOrDefault("gameroot", Path.Combine(mod, "..", "..", "..")));
    string profiles = Path.GetFullPath(options.GetValueOrDefault("profileroot", LocalProfile.DefaultRoot));
    var profile = new LocalProfile(game, mod, profiles);
    using var lease = profile.Acquire(menu);
    Console.WriteLine("Preparing isolated profiles...");
    var roots = Enumerable.Range(0, menu ? 1 : 2).Select(i => profile.Prepare(i, i)).ToArray();
    if (options.ContainsKey("prepareonly")) return 0;
    var pair = Guid.NewGuid();
    int port = LocalLaunch.PickPort();
    var children = new List<Process>();
    try
    {
        for (int i = 0; i < roots.Length; i++)
        {
            string name = options.GetValueOrDefault($"player{i+1}name", $"Player {i+1}");
            var info = LocalLaunch.Build(roots[i], pair, port, controls, name, i, i, test, layout, run);
            if (menu)
            {
                info.Environment.Remove("DCMM_LOCAL_PAIR");
                info.Environment["DCMM_TEST_PROFILE_ROOT"] = profiles;
            }
            var child = Process.Start(info) ?? throw new IOException($"Could not start Player {i+1}");
            children.Add(child);
            Console.WriteLine($"Player {i+1} PID {child.Id}");
        }
        foreach (var child in children) child.WaitForExit();
        return children.Any(child => child.ExitCode != 0) ? 1 : 0;
    }
    finally { foreach (var child in children) child.Dispose(); }
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    if (args.Length == 0 && !Console.IsInputRedirected) Console.ReadKey(true);
    return 1;
}
