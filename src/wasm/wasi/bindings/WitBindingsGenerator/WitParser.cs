// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Microsoft.Interop.Wit;

/// <summary>Parses a WIT file. The names of types and interfaces are resolved later, by <see cref="WitResolver"/>.</summary>
internal sealed class WitParser
{
    private readonly WitSource _source;
    private readonly string _text;
    private readonly Dictionary<string, WitPackage> _packages;
    private readonly Dictionary<string, InterfaceReference> _fileUses = [];
    private int _position;

    // The token at _position.
    private string _token = "";
    private int _tokenStart;
    private string? _docs;

    private WitParser(WitSource source, Dictionary<string, WitPackage> packages)
    {
        _source = source;
        _text = source.Text;
        _packages = packages;
        Next();
    }

    /// <summary>Returns the name of the package that the file declares for itself, if any.</summary>
    public static string? GetPackageId(WitSource source)
    {
        var parser = new WitParser(source, []);
        if (parser._token != "package")
        {
            return null;
        }

        parser.Next();
        (string ns, string name, string? version) = parser.ParsePackageName();
        return parser._token == "{" ? null : new WitPackage(ns, name, version).Id;
    }

    /// <summary>Adds what the file declares to the packages.</summary>
    /// <param name="source">The file.</param>
    /// <param name="packages">The packages by <see cref="WitPackage.Id"/>.</param>
    /// <param name="defaultPackageId">The package of the file if the file doesn't say. Another file of its directory does.</param>
    /// <returns>The top-level <c>use</c> declarations of the file by alias.</returns>
    public static Dictionary<string, InterfaceReference> Parse(WitSource source, Dictionary<string, WitPackage> packages, string? defaultPackageId)
    {
        var parser = new WitParser(source, packages);
        WitPackage? package = null;
        if (defaultPackageId is not null)
        {
            packages.TryGetValue(defaultPackageId, out package);
        }

        if (parser._token == "package")
        {
            int start = parser._position;
            string token = parser._token;
            int tokenStart = parser._tokenStart;
            parser.Next();
            WitPackage declared = parser.GetPackage(parser.ParsePackageName());
            if (parser.TryTake(";"))
            {
                package = declared;
            }
            else
            {
                parser._position = start;
                parser._token = token;
                parser._tokenStart = tokenStart;
            }
        }

        parser.ParsePackageItems(package, end: "");
        return parser._fileUses;
    }

    /// <summary>Copies an interface for an import or export with another name, which has types of its own.</summary>
    public static WitInterface Copy(WitInterface original, string name, WitWorld world)
    {
        var copy = new WitInterface(original.Package, name, original.Docs, original.Source, world, original.HasPlainName ? null : original);
        var parser = new WitParser(original.Source, []) { _position = original.BodyStart };
        parser.Next();
        parser.ParseInterfaceBody(copy);
        return copy;
    }

    private WitPackage GetPackage((string Namespace, string Name, string? Version) name)
    {
        var package = new WitPackage(name.Namespace, name.Name, name.Version);
        if (_packages.TryGetValue(package.Id, out WitPackage? existing))
        {
            return existing;
        }

        _packages.Add(package.Id, package);
        return package;
    }

    private void ParsePackageItems(WitPackage? package, string end)
    {
        while (_token != end)
        {
            string? docs = _docs;
            bool isEnabled = ParseGates();
            if (TryTake("package"))
            {
                WitPackage nested = GetPackage(ParsePackageName());
                Take("{");
                ParsePackageItems(nested, "}");
                Take("}");
                continue;
            }

            if (package is null)
            {
                throw Error("The file has no package, and neither do the others in its folder");
            }

            if (TryTake("use"))
            {
                InterfaceReference target = ParseReference();
                string alias = TryTake("as") ? TakeIdentifier() : target.Name;
                Take(";");
                _fileUses[alias] = target;
            }
            else if (TryTake("interface"))
            {
                var declared = new WitInterface(package, TakeIdentifier(), docs, _source);
                ParseInterfaceBody(declared);
                if (isEnabled)
                {
                    package.Interfaces[declared.Name] = declared;
                }
            }
            else if (TryTake("world"))
            {
                var world = new WitWorld(package, TakeIdentifier(), docs, _source);
                ParseWorldBody(world);
                if (isEnabled)
                {
                    package.Worlds[world.Name] = world;
                }
            }
            else
            {
                throw Error($"Expected an interface or a world instead of '{_token}'");
            }
        }
    }

    // @since, @deprecated and @unstable. Returns false for the last one, because unstable features are off by default.
    private bool ParseGates()
    {
        bool isEnabled = true;
        while (TryTake("@"))
        {
            if (_token == "external-id")
            {
                throw Error("'@external-id' is not supported");
            }

            isEnabled &= TakeIdentifier() != "unstable";
            Take("(");
            while (_token != ")")
            {
                if (_token.Length == 0)
                {
                    throw Error("Expected ')'");
                }

                Next();
            }
            Take(")");
        }

        return isEnabled;
    }

    private void ParseInterfaceBody(WitInterface declared)
    {
        declared.BodyStart = _tokenStart;
        Take("{");
        while (_token != "}")
        {
            ParseScopeItem(declared);
        }

        declared.BodyEnd = _tokenStart + 1;
        Take("}");
    }

    private void ParseWorldBody(WitWorld world)
    {
        Take("{");
        while (_token != "}")
        {
            int start = _tokenStart;
            int position = _position;
            string token = _token;
            string? docs = _docs;
            bool isEnabled = ParseGates();
            if (_token is "import" or "export")
            {
                bool isExport = _token == "export";
                Next();
                WorldItem item = ParseWorldItem(world, isExport, docs);
                if (isEnabled)
                {
                    world.Items.Add(item);
                }
            }
            else if (TryTake("include"))
            {
                InterfaceReference target = ParseReference();
                var names = new Dictionary<string, string>();
                if (TryTake("with"))
                {
                    Take("{");
                    foreach ((string name, string alias) in ParseNames())
                    {
                        names[name] = alias;
                    }
                    TryTake(";");
                }
                else
                {
                    Take(";");
                }

                var include = new IncludeDeclaration(target, names);
                if (isEnabled)
                {
                    world.Includes.Add(include);
                }
            }
            else
            {
                _tokenStart = start;
                _position = position;
                _token = token;
                _docs = docs;
                int typeCount = world.Types.Count;
                ParseScopeItem(world);
                if (world.Types.Count > typeCount)
                {
                    world.TypeDeclarations.Add((start, _tokenStart));
                }
            }
        }

        Take("}");
    }

    private WorldItem ParseWorldItem(WitWorld world, bool isExport, string? docs)
    {
        // This is 'name: func', 'name: interface', 'name: reference' or a reference, which can also have a colon.
        int start = _tokenStart;
        int position = _position;
        string token = _token;
        string name = TakeIdentifier();
        bool isPackage = _token == ":" && IsPackageName();
        if (!isPackage && TryTake(":"))
        {
            int itemStart = _tokenStart;
            WorldItem item;
            if (TryTake("interface"))
            {
                var inline = new WitInterface(world.Package, name, docs, _source, world);
                ParseInterfaceBody(inline);
                item = new WorldItem(isExport, name, null, inline, null);
            }
            else if (_token is "func" or "async" || IsAccessor)
            {
                item = new WorldItem(isExport, name, ParseFunction(name, docs, null, FunctionKind.Freestanding), null, null);
            }
            else
            {
                item = new WorldItem(isExport, name, null, null, ParseReference());
                Take(";");
            }

            item.Start = itemStart;
            item.End = _tokenStart;
            return item;
        }

        _tokenStart = start;
        _position = position;
        _token = token;
        InterfaceReference reference = ParseReference();
        Take(";");
        return new WorldItem(isExport, null, null, null, reference);
    }

    // Whether the colon at the current position is the one in 'namespace:package/name'.
    private bool IsPackageName()
    {
        int position = SkipTrivia(_position, out _);
        while (position < _text.Length && (char.IsLetterOrDigit(_text[position]) || _text[position] is '-' or '%'))
        {
            position++;
        }

        position = SkipTrivia(position, out _);
        return position < _text.Length && _text[position] == '/';
    }

    // A type, a use or a function.
    private void ParseScopeItem(WitScope scope)
    {
        string? docs = _docs;
        bool isEnabled = ParseGates();
        switch (_token)
        {
            case "use":
                Next();
                UseDeclaration use = ParseUse();
                if (isEnabled)
                {
                    scope.Uses.Add(use);
                }
                break;

            case "type" or "record" or "variant" or "enum" or "flags" or "resource" when PeekIsIdentifier():
                TypeDefinition definition = ParseType(scope, docs);
                if (isEnabled)
                {
                    scope.Types.Add(definition);
                }
                break;

            default:
                string name = TakeIdentifier();
                Take(":");
                WitFunction function = ParseFunction(name, docs, null, FunctionKind.Freestanding);
                if (isEnabled)
                {
                    scope.Functions.Add(function);
                }
                break;
        }
    }

    // Whether this is a declaration such as 'record name', and not a function that is named 'record'.
    private bool PeekIsIdentifier()
    {
        int position = SkipTrivia(_position, out _);
        return position < _text.Length && _text[position] != ':';
    }

    private UseDeclaration ParseUse()
    {
        InterfaceReference target = ParseReference();
        Take(".");
        Take("{");
        List<(string, string)> names = ParseNames();
        Take(";");
        return new UseDeclaration(target, names);
    }

    // The rest of '{name, name as alias}'.
    private List<(string Name, string Alias)> ParseNames()
    {
        var names = new List<(string, string)>();
        while (!TryTake("}"))
        {
            string name = TakeIdentifier();
            names.Add((name, TryTake("as") ? TakeIdentifier() : name));
            if (_token != "}")
            {
                Take(",");
            }
        }

        return names;
    }

    private TypeDefinition ParseType(WitScope scope, string? docs)
    {
        string keyword = _token;
        Next();
        string name = TakeIdentifier();
        switch (keyword)
        {
            case "type":
                Take("=");
                WitType target = ParseType();
                Take(";");
                return new AliasDefinition(scope, name, docs, target);

            case "record":
                return new RecordDefinition(scope, name, docs, ParseFields("{", "}"));

            case "resource":
                var resource = new ResourceDefinition(scope, name, docs);
                if (!TryTake(";"))
                {
                    ParseResourceBody(resource);
                }
                return resource;

            default:
                var cases = new List<WitCase>();
                Take("{");
                while (!TryTake("}"))
                {
                    string? caseDocs = _docs;
                    ParseGates();
                    string caseName = TakeIdentifier();
                    WitType? type = null;
                    if (keyword == "variant" && TryTake("("))
                    {
                        type = ParseType();
                        Take(")");
                    }

                    cases.Add(new WitCase(caseName, caseDocs, type));
                    if (_token != "}")
                    {
                        Take(",");
                    }
                }
                return new CasesDefinition(scope, name, docs, keyword switch { "variant" => CasesKind.Variant, "enum" => CasesKind.Enum, _ => CasesKind.Flags }, cases);
        }
    }

    private void ParseResourceBody(ResourceDefinition resource)
    {
        Take("{");
        while (!TryTake("}"))
        {
            string? docs = _docs;
            bool isEnabled = ParseGates();
            WitFunction function;
            string name = TakeIdentifier();
            if (name == "constructor" && _token == "(")
            {
                List<WitField> parameters = ParseFields("(", ")");
                WitType result = new UnresolvedType(resource.Name, isBorrow: false, _tokenStart);
                if (TryTake("->"))
                {
                    int start = _tokenStart;
                    result = ParseType();
                    if (result is not ResultType { Ok: UnresolvedType { IsBorrow: false } created } || created.Name != resource.Name)
                    {
                        throw new WitError($"The constructor can only return a result with '{resource.Name}'", _source, start);
                    }
                }

                Take(";");
                function = new WitFunction(name, docs, FunctionKind.Constructor, isAsync: false, resource, parameters, result);
            }
            else
            {
                Take(":");
                function = ParseFunction(name, docs, resource, TryTake("static") ? FunctionKind.Static : FunctionKind.Method);
            }

            if (isEnabled)
            {
                resource.Functions.Add(function);
            }
        }
    }

    private WitFunction ParseFunction(string name, string? docs, ResourceDefinition? resource, FunctionKind kind)
    {
        bool isAsync = TryTake("async");
        AccessorKind accessor = AccessorKind.None;
        if (!isAsync && IsAccessor)
        {
            accessor = _token == "get" ? AccessorKind.Get : AccessorKind.Set;
            Next();
        }
        else
        {
            Take("func");
        }

        List<WitField> parameters = ParseFields("(", ")");
        if (kind == FunctionKind.Method)
        {
            parameters.Insert(0, new WitField("self", null, new UnresolvedType(resource!.Name, isBorrow: true, _tokenStart)));
        }

        WitType? result = TryTake("->") ? ParseType() : null;
        Take(";");
        return new WitFunction(name, docs, kind, isAsync, resource, parameters, result, accessor);
    }

    // Whether the next token is one of the keywords for properties. These are also names.
    private bool IsAccessor
    {
        get
        {
            int position = SkipTrivia(_position, out _);
            return _token is "get" or "set" && position < _text.Length && _text[position] == '(';
        }
    }

    private List<WitField> ParseFields(string start, string end)
    {
        var fields = new List<WitField>();
        Take(start);
        while (!TryTake(end))
        {
            string? docs = _docs;
            ParseGates();
            string name = TakeIdentifier();
            Take(":");
            fields.Add(new WitField(name, docs, ParseType()));
            if (_token != end)
            {
                Take(",");
            }
        }

        return fields;
    }

    private WitType ParseType()
    {
        int start = _tokenStart;
        bool isKeyword = !_token.StartsWith("%", StringComparison.Ordinal);
        string name = TakeIdentifier();
        if (!isKeyword)
        {
            return new UnresolvedType(name, isBorrow: false, start);
        }

        switch (name)
        {
            case "bool": return new PrimitiveType(PrimitiveKind.Bool);
            case "u8": return new PrimitiveType(PrimitiveKind.U8);
            case "s8": return new PrimitiveType(PrimitiveKind.S8);
            case "u16": return new PrimitiveType(PrimitiveKind.U16);
            case "s16": return new PrimitiveType(PrimitiveKind.S16);
            case "u32": return new PrimitiveType(PrimitiveKind.U32);
            case "s32": return new PrimitiveType(PrimitiveKind.S32);
            case "u64": return new PrimitiveType(PrimitiveKind.U64);
            case "s64": return new PrimitiveType(PrimitiveKind.S64);
            case "f32": return new PrimitiveType(PrimitiveKind.F32);
            case "f64": return new PrimitiveType(PrimitiveKind.F64);
            case "char": return new PrimitiveType(PrimitiveKind.Char);
            case "string": return new PrimitiveType(PrimitiveKind.String);

            case "list":
                Take("<");
                WitType element = ParseType();
                int? length = TryTake(",") ? TakeLength() : null;
                Take(">");
                return new ListType(element, length);

            case "map":
                Take("<");
                int keyStart = _tokenStart;
                WitType key = ParseType();
                Take(",");
                WitType value = ParseType();
                Take(">");
                if (key is not PrimitiveType { Kind: not (PrimitiveKind.F32 or PrimitiveKind.F64) })
                {
                    throw new WitError("The keys of a map must be integers, strings, 'char' or 'bool'", _source, keyStart);
                }
                return new MapType(key, value);

            case "error-context":
                return new ErrorContextType();

            case "option":
                Take("<");
                WitType optional = ParseType();
                Take(">");
                return new OptionType(optional);

            case "result":
                WitType? ok = null;
                WitType? error = null;
                if (TryTake("<"))
                {
                    ok = TryTake("_") ? null : ParseType();
                    if (TryTake(","))
                    {
                        error = ParseType();
                    }
                    Take(">");
                }
                return new ResultType(ok, error);

            case "tuple":
                var elements = new List<WitType>();
                Take("<");
                while (!TryTake(">"))
                {
                    elements.Add(ParseType());
                    if (_token != ">")
                    {
                        Take(",");
                    }
                }
                return new TupleType(elements);

            case "stream" or "future":
                WitType? payload = null;
                if (TryTake("<"))
                {
                    payload = ParseType();
                    Take(">");
                }
                return new ChannelType(name == "stream", payload);

            case "own" or "borrow" when _token == "<":
                Take("<");
                var handle = new UnresolvedType(TakeIdentifier(), isBorrow: name == "borrow", start);
                Take(">");
                return handle;

            default:
                return new UnresolvedType(name, isBorrow: false, start);
        }
    }

    // 'name', or 'namespace:package/name@version'.
    private InterfaceReference ParseReference()
    {
        int start = _tokenStart;
        string first = TakeIdentifier();
        if (!TryTake(":"))
        {
            return new InterfaceReference(null, null, null, first, start);
        }

        string package = TakeIdentifier();
        Take("/");
        string name = TakeIdentifier();
        return new InterfaceReference(first, package, ParseVersion(), name, start);
    }

    private (string Namespace, string Name, string? Version) ParsePackageName()
    {
        string ns = TakeIdentifier();
        Take(":");
        string name = TakeIdentifier();
        return (ns, name, ParseVersion());
    }

    private string? ParseVersion()
    {
        if (_token != "@")
        {
            return null;
        }

        // A version isn't a sequence of tokens: '1.0.0-rc.1' has an identifier and 'use a:b/c@1.0.0.{d}' has a dot after it.
        int start = _position;
        int end = start;
        while (end < _text.Length && (char.IsLetterOrDigit(_text[end]) || _text[end] is '.' or '-' or '+'))
        {
            end++;
        }

        if (end > start && _text[end - 1] == '.')
        {
            end--;
        }

        _position = end;
        Next();
        return _text.Substring(start, end - start);
    }

    private bool TryTake(string token)
    {
        if (_token != token)
        {
            return false;
        }

        Next();
        return true;
    }

    private void Take(string token)
    {
        if (!TryTake(token))
        {
            throw Error($"Expected '{token}' instead of '{_token}'");
        }
    }

    private string TakeIdentifier()
    {
        string identifier = _token;
        if (identifier.Length == 0 || !(char.IsLetter(identifier[0]) || identifier[0] == '%'))
        {
            throw Error($"Expected a name instead of '{_token}'");
        }

        Next();
        return identifier.TrimStart('%');
    }

    private int TakeLength()
    {
        if (!int.TryParse(_token, NumberStyles.None, CultureInfo.InvariantCulture, out int length) || length == 0)
        {
            throw Error($"Expected a length instead of '{_token}'");
        }

        Next();
        return length;
    }

    private WitError Error(string message) => new(message, _source, _tokenStart);

    private void Next()
    {
        _position = SkipTrivia(_position, out _docs);
        _tokenStart = _position;
        if (_position == _text.Length)
        {
            _token = "";
            return;
        }

        char c = _text[_position];
        int end = _position + 1;
        if (char.IsLetterOrDigit(c) || c == '%')
        {
            while (end < _text.Length && (char.IsLetterOrDigit(_text[end]) || (_text[end] == '-' && end + 1 < _text.Length && char.IsLetterOrDigit(_text[end + 1]))))
            {
                end++;
            }
        }
        else if (c == '-' && end < _text.Length && _text[end] == '>')
        {
            end++;
        }

        _token = _text.Substring(_position, end - _position);
        _position = end;
    }

    private int SkipTrivia(int position, out string? docs)
    {
        StringBuilder? docsBuilder = null;
        while (position < _text.Length)
        {
            if (char.IsWhiteSpace(_text[position]) || _text[position] == '\uFEFF')
            {
                position++;
            }
            else if (string.CompareOrdinal(_text, position, "//", 0, 2) == 0)
            {
                int end = _text.IndexOf('\n', position);
                end = end < 0 ? _text.Length : end;
                if (string.CompareOrdinal(_text, position, "///", 0, 3) == 0)
                {
                    docsBuilder ??= new StringBuilder();
                    docsBuilder.Append(_text, position + 3, end - position - 3).Append('\n');
                }

                position = end;
            }
            else if (string.CompareOrdinal(_text, position, "/*", 0, 2) == 0)
            {
                int start = position;
                int depth = 0;
                do
                {
                    if (position + 1 >= _text.Length)
                    {
                        throw new WitError("The comment has no end", _source, start);
                    }

                    if (string.CompareOrdinal(_text, position, "/*", 0, 2) == 0)
                    {
                        depth++;
                        position += 2;
                    }
                    else if (string.CompareOrdinal(_text, position, "*/", 0, 2) == 0)
                    {
                        depth--;
                        position += 2;
                    }
                    else
                    {
                        position++;
                    }
                }
                while (depth > 0);
            }
            else
            {
                break;
            }
        }

        docs = docsBuilder?.ToString();
        return position;
    }
}