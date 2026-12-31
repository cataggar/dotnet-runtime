// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Microsoft.Interop.Wit;

/// <summary>Generates C# bindings for a world in the WIT files of a project.</summary>
[Generator(LanguageNames.CSharp)]
public sealed class WitBindingsGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor s_error = new(
        "WIT0001", "The WIT files can't be used", "{0}", "WitBindings", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValueProvider<ImmutableArray<(string Path, string Text, string World)>> files = context.AdditionalTextsProvider
            .Where(static file => file.Path.EndsWith(".wit", StringComparison.OrdinalIgnoreCase))
            .Combine(context.AnalyzerConfigOptionsProvider)
            .Select(static (input, cancellationToken) =>
            {
                (AdditionalText file, var options) = input;
                options.GetOptions(file).TryGetValue("build_metadata.AdditionalFiles.WitWorld", out string? world);
                return (file.Path, Text: file.GetText(cancellationToken)?.ToString() ?? "", World: world ?? "");
            })
            .Collect();

        context.RegisterSourceOutput(files, static (context, files) =>
        {
            if (files.IsEmpty)
            {
                return;
            }

            try
            {
                var resolver = new WitResolver(files.Select(static file => new WitSource(file.Path, file.Text)));
                ResolvedWorld world = resolver.ResolveWorld(files.Select(static file => file.World).FirstOrDefault(static world => world.Length > 0));
                foreach ((string name, string text) in CSharpEmitter.Emit(world))
                {
                    context.AddSource(name, SourceText.From(text, Encoding.UTF8));
                }

                context.AddSource("WitRuntime.g.cs", SourceText.From(GetRuntimeSource(), Encoding.UTF8));
            }
            catch (WitError e)
            {
                context.ReportDiagnostic(Diagnostic.Create(s_error, GetLocation(e), e.Message));
            }
        });
    }

    private static Location GetLocation(WitError error)
    {
        if (error.File is null)
        {
            return Location.None;
        }

        LinePosition position = SourceText.From(error.File.Text).Lines.GetLinePosition(error.Position);
        return Location.Create(error.File.Path, new TextSpan(error.Position, 0), new LinePositionSpan(position, position));
    }

    private static string GetRuntimeSource()
    {
        using Stream stream = typeof(WitBindingsGenerator).Assembly.GetManifestResourceStream("WitRuntime.cs")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
