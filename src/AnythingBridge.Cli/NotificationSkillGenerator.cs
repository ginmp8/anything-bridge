using System.Text;

namespace AnythingBridge;

/// <summary>Renders the fixed, reviewed xfce4-notifyd read-only adapter contract.</summary>
internal static class NotificationSkillGenerator
{
    internal static bool TryRender(out string skill)
    {
        var manifest = NotificationAdapterManifestStore.Create(new string('0', 64));
        if (manifest.Version != 1 || manifest.Status != "active" ||
            !manifest.Methods.SequenceEqual(["GetServerInformation", "GetCapabilities"]))
        {
            skill = string.Empty;
            return false;
        }

        var builder = new StringBuilder();
        builder.AppendLine("---");
        builder.AppendLine("name: notification-xfce4-notifyd");
        builder.AppendLine("description: Read server information or capabilities from the reviewed xfce4-notifyd notification service.");
        builder.AppendLine("---");
        builder.AppendLine();
        builder.AppendLine("# notification-xfce4-notifyd");
        builder.AppendLine();
        builder.AppendLine("## Activation and consent");
        builder.AppendLine();
        builder.AppendLine("Use only when the operator explicitly requests one of the two read-only queries below and explicitly consents to contacting the local notification service. Ask for consent before either invocation. This Skill does not grant authority or count as consent.");
        builder.AppendLine("Use only the declared command and the operator-supplied absolute manifest path. Never infer other methods, arguments, destinations, or commands.");
        builder.AppendLine();
        builder.AppendLine("## Prerequisites");
        builder.AppendLine();
        builder.AppendLine("- Linux with the reviewed Debian `xfce4-notifyd` package version `0.9.7-2` on a reachable local session D-Bus.");
        builder.AppendLine("- An operator-reviewed, active version 1 notification manifest and `/usr/bin/gdbus` whose current SHA-256 fingerprint matches that manifest.");
        builder.AppendLine("- The bridge's notification adapter is available. Calls revalidate the manifest and executable fingerprint and apply the adapter's local-bus policy.");
        builder.AppendLine();
        builder.AppendLine("## Allowed invocations");
        builder.AppendLine();
        builder.AppendLine("1. `anything notification get-server-information <absolute-reviewed-manifest-file> --confirm`");
        builder.AppendLine("2. `anything notification get-capabilities <absolute-reviewed-manifest-file> --confirm`");
        builder.AppendLine();
        builder.AppendLine("`--confirm` is required by the CLI, and the operator's explicit consent is still required before running either command. Replace the placeholder only with the reviewed manifest path supplied by the operator.");
        builder.AppendLine();
        builder.AppendLine("## Result schema and exit codes");
        builder.AppendLine();
        builder.AppendLine("- `get-server-information`: JSON object with string fields `name`, `vendor`, `version`, and `specificationVersion`.");
        builder.AppendLine("- `get-capabilities`: JSON object with a `capabilities` array of unique capability-name strings.");
        builder.AppendLine("- Exit `0`: the typed result was returned. Exit `1`: manifest, bus, runtime, or backend validation or execution failed. Exit `2`: unsupported platform or invalid command arguments.");
        builder.AppendLine();
        builder.AppendLine("## Compatibility and limitations");
        builder.AppendLine();
        builder.AppendLine("This contract targets Debian `xfce4-notifyd` `0.9.7-2` and Desktop Notifications specification `1.2`. Server information is self-reported and does not authenticate the service. Capability names are validated by the adapter; unsupported names and malformed responses fail closed. The adapter only reads server information and capabilities. This Skill does not install packages, start a service, pin or change a manifest, or grant access.");
        skill = builder.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
        return true;
    }
}
