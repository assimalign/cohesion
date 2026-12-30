using System.Text;

// Deviates from the repo RootNamespace rule per design decision: linked SDK source keeps the build task namespace.
namespace Assimalign.Cohesion.Build.Tasks.Internal;

internal static class StringBuilderExtensions
{
    extension(StringBuilder builder)
    {
        public StringBuilder AppendTabbedLine(ushort tabs, string value)
        {
            foreach (string line in value.Split('\n'))
            {
                builder.Append('\t', tabs).AppendLine(line.Replace("\r", string.Empty));
            }

            return builder;
        }
    }
}
