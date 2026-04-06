using System.Text;
using System.Text.RegularExpressions;

namespace WxAppUnpacker.Core;

public static class JavaScriptCompatibilityPatcher
{
    private static readonly Regex UpdateDeviceTypeCommitRegex = new(
        @"(?<target>(?:[\w$]+(?:\.[\w$]+)*))\.commit\(\s*(?<quote>['""])UPDATE_DEVICETYPE\k<quote>\s*,\s*(?<value>[^)]*?)\s*\)",
        RegexOptions.Compiled);

    private static readonly (string Name, string ClearMethod)[] TimerHandles =
    [
        ("mIntervalNo", "clearInterval"),
        ("tIntervalNo", "clearInterval"),
        ("fIntervalNo", "clearInterval"),
        ("sIntervalNo", "clearInterval"),
        ("againTimeOut", "clearTimeout"),
        ("endImgUploadOut", "clearTimeout")
    ];

    public static string Apply(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return source;
        }

        string patched = GuardUnknownUpdateDeviceTypeCommit(source);
        patched = AugmentLifecycleTimerCleanup(patched);
        return patched;
    }

    private static string GuardUnknownUpdateDeviceTypeCommit(string source)
    {
        return UpdateDeviceTypeCommitRegex.Replace(
            source,
            match =>
            {
                string target = match.Groups["target"].Value;
                string value = match.Groups["value"].Value.Trim();
                string quote = match.Groups["quote"].Value;
                var builder = new StringBuilder(target.Length * 8 + value.Length + 160);
                builder.Append('(');
                builder.Append(target);
                builder.Append(" && ");
                builder.Append(target);
                builder.Append("._mutations && ");
                builder.Append(target);
                builder.Append("._mutations.UPDATE_DEVICETYPE ? ");
                builder.Append(target);
                builder.Append(".commit.call(");
                builder.Append(target);
                builder.Append(", ");
                builder.Append(quote);
                builder.Append("UPDATE_DEVICETYPE");
                builder.Append(quote);
                builder.Append(", ");
                builder.Append(value);
                builder.Append(") : ");
                builder.Append(target);
                builder.Append(" && ");
                builder.Append(target);
                builder.Append(".state && (");
                builder.Append(target);
                builder.Append(".state.vuex_deviceType = ");
                builder.Append(value);
                builder.Append("))");
                return builder.ToString();
            });
    }

    private static string AugmentLifecycleTimerCleanup(string source)
    {
        (string Name, string ClearMethod)[] handles = TimerHandles
            .Where(handle => source.Contains(handle.Name, StringComparison.Ordinal))
            .ToArray();

        if (handles.Length == 0)
        {
            return source;
        }

        bool foundOnUnload = false;
        bool foundOnHide = false;

        string patched = PatchLifecycleMethod(source, "onUnload", handles, ref foundOnUnload);
        patched = PatchLifecycleMethod(patched, "onHide", handles, ref foundOnHide);

        if (!foundOnHide && foundOnUnload)
        {
            patched = InsertOnHideAfterOnUnload(patched, handles);
        }

        return patched;
    }

    private static string PatchLifecycleMethod(
        string source,
        string methodName,
        IReadOnlyList<(string Name, string ClearMethod)> handles,
        ref bool foundMethod)
    {
        Regex methodRegex = new(
            $@"{Regex.Escape(methodName)}\s*:\s*function\s*\((?<args>[^)]*)\)\s*\{{(?<body>[\s\S]*?)\}}(?<suffix>\s*,?)",
            RegexOptions.Compiled);

        Match match = methodRegex.Match(source);
        if (!match.Success)
        {
            return source;
        }

        foundMethod = true;

        string body = match.Groups["body"].Value;
        List<string> missingStatements = handles
            .Where(handle => !body.Contains(
                $"{handle.ClearMethod}(this.{handle.Name})",
                StringComparison.Ordinal))
            .Select(handle => $"{handle.ClearMethod}(this.{handle.Name});")
            .ToList();

        if (missingStatements.Count == 0)
        {
            return source;
        }

        var builder = new StringBuilder(body.Length + missingStatements.Sum(statement => statement.Length + 2) + 4);
        string trimmedBody = body.TrimEnd();
        builder.Append(trimmedBody);
        if (!string.IsNullOrWhiteSpace(trimmedBody))
        {
            if (!trimmedBody.EndsWith(';') &&
                !trimmedBody.EndsWith('{') &&
                !trimmedBody.EndsWith('}'))
            {
                builder.Append(';');
            }

            builder.AppendLine();
        }

        foreach (string statement in missingStatements)
        {
            builder.Append(statement);
            builder.AppendLine();
        }

        string replacement = string.Concat(
            methodName,
            ": function (",
            match.Groups["args"].Value,
            ") {",
            builder.ToString(),
            "}",
            match.Groups["suffix"].Value);

        return source[..match.Index] + replacement + source[(match.Index + match.Length)..];
    }

    private static string InsertOnHideAfterOnUnload(string source, IReadOnlyList<(string Name, string ClearMethod)> handles)
    {
        Regex onUnloadRegex = new(
            @"onUnload\s*:\s*function\s*\((?<args>[^)]*)\)\s*\{(?<body>[\s\S]*?)\}(?<suffix>\s*,?)",
            RegexOptions.Compiled);

        Match match = onUnloadRegex.Match(source);
        if (!match.Success)
        {
            return source;
        }

        string onHideBody = string.Join(
            Environment.NewLine,
            handles.Select(handle => $"{handle.ClearMethod}(this.{handle.Name});"));
        string separator = string.IsNullOrWhiteSpace(match.Groups["suffix"].Value) ? "," : string.Empty;
        string insertion = string.Concat(
            match.Value,
            separator,
            " onHide: function () {",
            onHideBody,
            " },");

        return source[..match.Index] + insertion + source[(match.Index + match.Length)..];
    }
}
