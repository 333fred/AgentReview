namespace AgentReview.Token;

internal static class CredentialProtocol
{
    internal static bool ShouldGetToken(string operation, TextReader input)
    {
        if (operation != "get")
            return false;

        string? protocol = null;
        string? host = null;
        while (input.ReadLine() is { Length: > 0 } line)
        {
            var separator = line.IndexOf('=');
            if (separator <= 0)
                return false;

            switch (line.AsSpan(0, separator))
            {
                case "protocol" when protocol is null:
                    protocol = line[(separator + 1)..];
                    break;
                case "host" when host is null:
                    host = line[(separator + 1)..];
                    break;
                case "protocol":
                case "host":
                    return false;
            }
        }

        return protocol == "https" && string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase);
    }
}
