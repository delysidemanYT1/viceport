namespace PortCatalog;

internal sealed record ConsoleProfileView(string? Selected, string? Reason);

internal sealed class ConsoleProfiles(StateStore db)
{
    public ConsoleProfileView Describe(PortSpec port, PortInstall install)
    {
        return new(Read(port), !Supported(port, install)
            ? "Le lanceur de cette version ne permet pas de changer de profil Xbox depuis VicePort."
            : null);
    }

    public string? Selected(PortSpec port, PortInstall install) =>
        Supported(port, install) ? Read(port) : null;

    public void Set(PortSpec port, PortInstall install, string? value)
    {
        if (value is not (null or "series-s" or "series-x"))
            throw new System.IO.IOException("Choisis un profil Xbox valide.");
        if (value is not null && !Supported(port, install))
            throw new System.IO.IOException("Cette version ne propose pas de choix de profil Xbox.");
        db.Set("console-profile:" + port.Id, value);
    }

    public static IEnumerable<string> ApplyArguments(PortSpec port, PortInstall install, string? profile)
    {
        var args = install.Runtime!.Args;
        if (profile is null) return args;
        if (UsesTrustMenu(port, install))
            return profile == "series-x" ? args.Where(arg => arg != "--series-s") :
                args.Contains("--series-s") ? args : [.. args, "--series-s"];
        var index = ConsoleIndex(args);
        return index >= 0 ? args.Select((arg, i) => i == index ? profile : arg) : args;
    }

    public static bool UsesTrustMenu(PortSpec port, PortInstall install) =>
        port.Id == "victory-nvidia" && install.Runtime?.Args.FirstOrDefault() == "play" &&
        Version.TryParse(install.Version.TrimStart('v'), out var version) && version >= new Version(2026, 11, 29, 3);

    private string? Read(PortSpec port) => db.Get<string>("console-profile:" + port.Id);

    private static bool Supported(PortSpec port, PortInstall install) => install.Runtime is { } runtime
        ? UsesTrustMenu(port, install) || ConsoleIndex(runtime.Args) >= 0
        : port.Adapter is "flamingo" or "fxceless";

    private static int ConsoleIndex(string[] args)
    {
        var flag = Array.IndexOf(args, "--console");
        return flag >= 0 && flag + 1 < args.Length && args[flag + 1] is "series-s" or "series-x" ? flag + 1 : -1;
    }
}
