namespace ServerPulse.Agent;

internal sealed record AgentInvocation(bool CheckMode, string? ConfigFile, string[] HostArguments)
{
    public static AgentInvocation Parse(string[] args)
    {
        var checkMode = args.Contains("--check", StringComparer.OrdinalIgnoreCase);
        string? configFile = null;
        var hostArguments = new List<string>();

        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            if (argument.Equals("--check", StringComparison.OrdinalIgnoreCase))
                continue;

            if (argument.Equals("--check-config", StringComparison.OrdinalIgnoreCase) ||
                argument.StartsWith("--check-config=", StringComparison.OrdinalIgnoreCase))
            {
                var configIndex = index + 1;
                if (!checkMode || configFile is not null || !argument.Equals("--check-config", StringComparison.OrdinalIgnoreCase) ||
                    configIndex >= args.Length || !Path.IsPathFullyQualified(args[configIndex]))
                {
                    throw new ArgumentException("Use --check --check-config followed by an absolute appsettings.json path.");
                }

                configFile = args[configIndex];
                index = configIndex;
                continue;
            }

            hostArguments.Add(argument);
        }

        return new AgentInvocation(checkMode, configFile, hostArguments.ToArray());
    }
}
