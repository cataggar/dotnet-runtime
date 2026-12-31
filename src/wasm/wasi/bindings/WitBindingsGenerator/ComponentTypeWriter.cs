// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Microsoft.Interop.Wit;

/// <summary>
/// Writes a world with the interfaces that it needs as one WIT file, which describes the component to the linker.
/// </summary>
internal static class ComponentTypeWriter
{
    public static string Write(ResolvedWorld resolved)
    {
        WitWorld world = resolved.World;
        var builder = new StringBuilder();
        builder.Append("package ").Append(world.Package.Id).Append(";\n");

        WitInterface[] interfaces = [.. resolved.ImportedInterfaces.Concat(resolved.ExportedInterfaces).Distinct()];
        foreach (WitInterface @interface in interfaces.Where(@interface => !@interface.IsInline && @interface.Package == world.Package))
        {
            AppendInterface(builder, @interface);
        }

        builder.Append("world %").Append(world.Name).Append(" {\n");
        AppendReferences(builder, "import", resolved.ImportedInterfaces);
        foreach (WitWorld declaring in resolved.AllWorlds)
        {
            // Names in the text of another package can refer to its interfaces.
            if (declaring.Package != world.Package && declaring.Uses.Any(static use => use.Target.Package is null))
            {
                throw new WitError("Worlds of other packages that use types of their own package can't be included", declaring.Source, 0);
            }

            foreach ((int start, int end) in declaring.Declarations)
            {
                AppendText(builder, declaring.Source.Text, start, end);
            }
        }
        AppendReferences(builder, "export", resolved.ExportedInterfaces);
        builder.Append("}\n");

        // Linkers for WASI 0.3 have its packages. Some don't expect other definitions of them
        // (https://github.com/wazig-dev/wazig/issues/425).
        foreach (IGrouping<WitPackage, WitInterface> package in interfaces.Where(@interface => !@interface.IsInline && @interface.Package != world.Package).GroupBy(static @interface => @interface.Package))
        {
            if (package.Key.Namespace == "wasi" && package.Key.Version?.StartsWith("0.3.", System.StringComparison.Ordinal) == true)
            {
                continue;
            }

            builder.Append("package ").Append(package.Key.Id).Append(" {\n");
            foreach (WitInterface @interface in package)
            {
                AppendInterface(builder, @interface);
            }
            builder.Append("}\n");
        }

        return builder.ToString();
    }

    private static void AppendReferences(StringBuilder builder, string direction, List<WitInterface> interfaces)
    {
        foreach (WitInterface @interface in interfaces.Where(static @interface => !@interface.IsInline))
        {
            builder.Append(direction).Append(' ').Append(@interface.Id).Append(";\n");
        }
    }

    private static void AppendInterface(StringBuilder builder, WitInterface @interface)
    {
        builder.Append("interface %").Append(@interface.Name).Append(' ');
        AppendText(builder, @interface.Source.Text, @interface.BodyStart, @interface.BodyEnd);
    }

    // The text of the source without its comments.
    private static void AppendText(StringBuilder builder, string text, int start, int end)
    {
        bool isAtLineStart = false;
        for (int i = start; i < end;)
        {
            if (text[i] == '/' && text[i + 1] == '/')
            {
                while (i < end && text[i] != '\n')
                {
                    i++;
                }
            }
            else if (text[i] == '/' && text[i + 1] == '*')
            {
                int depth = 0;
                do
                {
                    int change = text[i] == '/' && text[i + 1] == '*' ? 1 : text[i] == '*' && text[i + 1] == '/' ? -1 : 0;
                    depth += change;
                    i += change == 0 ? 1 : 2;
                }
                while (depth > 0);
            }
            else if (text[i] is ' ' or '\t' or '\r' or '\n')
            {
                bool hasLineBreak = false;
                for (; i < end && text[i] is ' ' or '\t' or '\r' or '\n'; i++)
                {
                    hasLineBreak |= text[i] == '\n';
                }

                if (!isAtLineStart)
                {
                    builder.Append(hasLineBreak ? '\n' : ' ');
                    isAtLineStart = hasLineBreak;
                }
            }
            else
            {
                builder.Append(text[i++]);
                isAtLineStart = false;
            }
        }

        builder.Append('\n');
    }
}
