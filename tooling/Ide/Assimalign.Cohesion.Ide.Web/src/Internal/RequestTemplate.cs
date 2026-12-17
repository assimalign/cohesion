using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Ide.Web.Internal;

internal sealed record RequestTemplate(string Method, string Pattern,
    IReadOnlyDictionary<string, string>? Examples = null, string? JsonBody = null)
{
    internal string Render()
    {
        var declarations = new StringBuilder();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var request = new StringBuilder(Method).Append(' ');
        if (!Pattern.StartsWith('/')) { request.Append('/'); }

        for (int i = 0; i < Pattern.Length; i++)
        {
            if (Pattern[i] != '{')
            {
                request.Append(Pattern[i]);
                continue;
            }

            // A route can include catch-all markers, constraints, defaults and optional
            // parameters. A constraint can itself contain braces (e.g. a regex count).
            int depth = 1;
            int end = i + 1;
            while (end < Pattern.Length && depth > 0)
            {
                switch (Pattern[end++])
                {
                    case '{': depth++; break;
                    case '}': depth--; break;
                }
            }
            if (depth != 0) { request.Append(Pattern.AsSpan(i)); break; }
            var parameter = Pattern.AsSpan(i + 1, end - i - 2).TrimStart('*');
            int suffix = parameter.IndexOfAny(':', '=', '?');
            string name = (suffix < 0 ? parameter : parameter[..suffix]).ToString();
            if (names.Add(name))
            {
                declarations.Append('@').Append(name).Append(" = ").Append(Examples?.GetValueOrDefault(name)).Append('\n');
            }
            request.Append("{{").Append(name).Append("}}");
            i = end - 1;
        }
        if (JsonBody is not null)
        {
            request.Append("\nContent-Type: application/json\n\n").Append(JsonBody);
        }
        if (declarations.Length > 0) { declarations.Append('\n'); }
        return declarations.Append(request).ToString();
    }
}
