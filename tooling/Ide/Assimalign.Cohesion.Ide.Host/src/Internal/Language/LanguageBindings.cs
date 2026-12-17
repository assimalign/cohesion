using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Assimalign.Cohesion.Ide.Host.Internal;

// Session state belongs to the tool channel and survives LSP reconnects.
internal sealed class LanguageBindings
{
    private readonly ConcurrentDictionary<string, DocumentBind> _targets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ILanguageTool> _tools = new(StringComparer.Ordinal);

    internal LanguageBindings(IEnumerable<ITool> tools)
    {
        foreach (var tool in tools.OfType<ILanguageTool>())
        {
            foreach (var language in tool.Languages)
            {
                _tools.Add(language.Id, tool);
            }
        }
    }

    internal bool Enabled => _tools.Count != 0;

    internal void Bind(DocumentBind binding)
    {
        if (binding.TargetNodeId != default && _tools.TryGetValue(binding.Language, out var tool)
            && tool.Descriptor.Id == binding.ToolId)
        {
            _targets[Key(binding.Uri)] = binding;
        }
    }

    internal void Unbind(DocumentUnbind document) => _targets.TryRemove(Key(document.Uri), out _);

    internal (ILanguageTool Tool, LanguageDocument Document)? Resolve(LspDocument document)
    {
        _targets.TryGetValue(Key(document.Uri), out var binding);
        string language = binding?.Language ?? Language(document.Uri, document.LanguageId);
        return _tools.TryGetValue(language, out var tool)
            ? (tool, new LanguageDocument(language, document.Text, binding?.TargetNodeId))
            : null;
    }

    internal static string Key(string uri)
    {
        if (!uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(uri, UriKind.Absolute, out var file) || !file.IsFile)
        {
            return uri;
        }

        string path = file.LocalPath;
        if (OperatingSystem.IsWindows() && path.Length >= 3 && path[0] is '/' or '\\' && path[2] == ':')
        {
            // Some clients encode the drive colon, so Uri did not recognize a drive path.
            path = path[1..];
        }
        if (Path.IsPathFullyQualified(path))
        {
            path = Path.GetFullPath(path);
        }
        return "file:" + (OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path);
    }

    private static string Language(string uri, string id)
    {
        string path = Uri.TryCreate(uri, UriKind.Absolute, out var parsed) ? parsed.AbsolutePath : uri;
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".csql" => "sql",
            ".coql" => "oql",
            ".cgql" => "gql",
            ".chttp" => "http",
            _ => id.ToLowerInvariant() switch
            {
                "cohesion-sql" or "cohesion.sql" => "sql",
                "cohesion-oql" or "cohesion.oql" => "oql",
                "cohesion-gql" or "cohesion.gql" => "gql",
                "cohesion-http" or "cohesion.http" => "http",
                _ => id
            }
        };
    }
}
