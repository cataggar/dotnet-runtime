// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;

namespace Microsoft.Interop.Wit;

internal enum CoreType { I32, I64, F32, F64 }

/// <summary>
/// The layout of types in the canonical ABI for wasm32. See
/// https://github.com/WebAssembly/component-model/blob/main/design/mvp/CanonicalABI.md.
/// </summary>
internal static class CanonicalAbi
{
    public const int MaxFlatParameters = 16;
    public const int MaxFlatAsyncParameters = 4;
    public const int MaxFlatResults = 1;

    public static int AlignUp(int offset, int alignment) => (offset + alignment - 1) / alignment * alignment;

    public static int GetAlignment(WitType type)
    {
        switch (type)
        {
            case PrimitiveType { Kind: PrimitiveKind.Bool or PrimitiveKind.U8 or PrimitiveKind.S8 }:
                return 1;
            case PrimitiveType { Kind: PrimitiveKind.U16 or PrimitiveKind.S16 }:
                return 2;
            case PrimitiveType { Kind: PrimitiveKind.U64 or PrimitiveKind.S64 or PrimitiveKind.F64 }:
                return 8;
            case ListType { Length: not null } list:
                return GetAlignment(list.Element);
            case TupleType tuple:
                return GetRecordAlignment(tuple.Elements);
            case OptionType option:
                return GetAlignment(option.Element);
            case ResultType result:
                return GetVariantAlignment(2, [result.Ok, result.Error]);
            case DefinedType { Definition: RecordDefinition record }:
                return GetRecordAlignment(GetFieldTypes(record));
            case DefinedType { Definition: CasesDefinition { Kind: CasesKind.Flags } flags }:
                return GetFlagsSize(flags);
            case DefinedType { Definition: CasesDefinition cases }:
                return GetVariantAlignment(cases.Cases.Count, GetCaseTypes(cases));
            default:
                return 4;
        }
    }

    public static int GetSize(WitType type)
    {
        switch (type)
        {
            case ListType { Length: int length } list:
                return length * GetSize(list.Element);
            case PrimitiveType { Kind: PrimitiveKind.String } or ListType or MapType:
                return 8;
            case TupleType tuple:
                return GetFieldOffsets(tuple.Elements)[tuple.Elements.Count];
            case OptionType option:
                return GetVariantSize(2, [option.Element]);
            case ResultType result:
                return GetVariantSize(2, [result.Ok, result.Error]);
            case DefinedType { Definition: RecordDefinition record }:
                return GetFieldOffsets(GetFieldTypes(record))[record.Fields.Count];
            case DefinedType { Definition: CasesDefinition { Kind: CasesKind.Flags } flags }:
                return GetFlagsSize(flags);
            case DefinedType { Definition: CasesDefinition cases }:
                return GetVariantSize(cases.Cases.Count, GetCaseTypes(cases));
            default:
                return GetAlignment(type);
        }
    }

    /// <summary>Returns the offsets of the fields, followed by the size of the record.</summary>
    public static int[] GetFieldOffsets(IReadOnlyList<WitType> fields)
    {
        int[] offsets = new int[fields.Count + 1];
        int offset = 0;
        for (int i = 0; i < fields.Count; i++)
        {
            offsets[i] = AlignUp(offset, GetAlignment(fields[i]));
            offset = offsets[i] + GetSize(fields[i]);
        }

        offsets[fields.Count] = AlignUp(offset, GetRecordAlignment(fields));
        return offsets;
    }

    public static int GetRecordAlignment(IReadOnlyList<WitType> fields)
    {
        int alignment = 1;
        foreach (WitType field in fields)
        {
            alignment = Math.Max(alignment, GetAlignment(field));
        }

        return alignment;
    }

    /// <summary>Returns the size of the number of the case in memory.</summary>
    public static int GetDiscriminantSize(int caseCount) => caseCount <= 0x100 ? 1 : caseCount <= 0x10000 ? 2 : 4;

    public static int GetPayloadOffset(int caseCount, IReadOnlyList<WitType?> cases) =>
        AlignUp(GetDiscriminantSize(caseCount), GetPayloadAlignment(cases));

    private static int GetPayloadAlignment(IReadOnlyList<WitType?> cases)
    {
        int alignment = 1;
        foreach (WitType? @case in cases)
        {
            alignment = Math.Max(alignment, @case is null ? 1 : GetAlignment(@case));
        }

        return alignment;
    }

    private static int GetVariantAlignment(int caseCount, IReadOnlyList<WitType?> cases) =>
        Math.Max(GetDiscriminantSize(caseCount), GetPayloadAlignment(cases));

    private static int GetVariantSize(int caseCount, IReadOnlyList<WitType?> cases)
    {
        int payloadSize = 0;
        foreach (WitType? @case in cases)
        {
            payloadSize = Math.Max(payloadSize, @case is null ? 0 : GetSize(@case));
        }

        return AlignUp(GetPayloadOffset(caseCount, cases) + payloadSize, GetVariantAlignment(caseCount, cases));
    }

    private static int GetFlagsSize(CasesDefinition flags) => flags.Cases.Count <= 8 ? 1 : flags.Cases.Count <= 16 ? 2 : 4;

    /// <summary>Adds the core types that a value consists of when it is passed in parameters or as a result.</summary>
    public static void Flatten(WitType? type, List<CoreType> flat)
    {
        switch (type)
        {
            case null:
                break;
            case PrimitiveType { Kind: PrimitiveKind.U64 or PrimitiveKind.S64 }:
                flat.Add(CoreType.I64);
                break;
            case PrimitiveType { Kind: PrimitiveKind.F32 }:
                flat.Add(CoreType.F32);
                break;
            case PrimitiveType { Kind: PrimitiveKind.F64 }:
                flat.Add(CoreType.F64);
                break;
            case ListType { Length: int length } list:
                // More values than these are never passed flat.
                for (int i = 0; i < length && i <= MaxFlatParameters; i++)
                {
                    Flatten(list.Element, flat);
                }
                break;
            case PrimitiveType { Kind: PrimitiveKind.String } or ListType or MapType:
                flat.Add(CoreType.I32);
                flat.Add(CoreType.I32);
                break;
            case TupleType tuple:
                foreach (WitType element in tuple.Elements)
                {
                    Flatten(element, flat);
                }
                break;
            case OptionType option:
                FlattenCases([option.Element], flat);
                break;
            case ResultType result:
                FlattenCases([result.Ok, result.Error], flat);
                break;
            case DefinedType { Definition: RecordDefinition record }:
                foreach (WitField field in record.Fields)
                {
                    Flatten(field.Type, flat);
                }
                break;
            case DefinedType { Definition: CasesDefinition { Kind: CasesKind.Variant } variant }:
                FlattenCases(GetCaseTypes(variant), flat);
                break;
            default:
                flat.Add(CoreType.I32);
                break;
        }
    }

    // The number of the case is followed by values that can hold those of each case.
    private static void FlattenCases(IReadOnlyList<WitType?> cases, List<CoreType> flat)
    {
        flat.Add(CoreType.I32);
        int start = flat.Count;
        foreach (WitType? @case in cases)
        {
            var caseFlat = new List<CoreType>();
            Flatten(@case, caseFlat);
            for (int i = 0; i < caseFlat.Count; i++)
            {
                if (start + i == flat.Count)
                {
                    flat.Add(caseFlat[i]);
                }
                else if (flat[start + i] != caseFlat[i])
                {
                    flat[start + i] = flat[start + i] is CoreType.I32 or CoreType.F32 && caseFlat[i] is CoreType.I32 or CoreType.F32 ? CoreType.I32 : CoreType.I64;
                }
            }
        }
    }

    public static WitType[] GetFieldTypes(RecordDefinition record)
    {
        WitType[] types = new WitType[record.Fields.Count];
        for (int i = 0; i < types.Length; i++)
        {
            types[i] = record.Fields[i].Type;
        }

        return types;
    }

    public static WitType?[] GetCaseTypes(CasesDefinition cases)
    {
        WitType?[] types = new WitType?[cases.Cases.Count];
        for (int i = 0; i < types.Length; i++)
        {
            types[i] = cases.Cases[i].Type;
        }

        return types;
    }

    /// <summary>
    /// Adds the streams and futures in a type. The canonical ABI names their functions after a function whose signature
    /// has them, and their number in it.
    /// </summary>
    public static void FindChannels(WitType? type, List<ChannelType> channels)
    {
        switch (type)
        {
            case ListType list:
                FindChannels(list.Element, channels);
                break;
            case MapType map:
                FindChannels(map.Value, channels);
                break;
            case OptionType option:
                FindChannels(option.Element, channels);
                break;
            case ResultType result:
                FindChannels(result.Ok, channels);
                FindChannels(result.Error, channels);
                break;
            case TupleType tuple:
                foreach (WitType element in tuple.Elements)
                {
                    FindChannels(element, channels);
                }
                break;
            case ChannelType channel:
                FindChannels(channel.Element, channels);
                channels.Add(channel);
                break;
            case DefinedType { Definition: RecordDefinition record }:
                foreach (WitField field in record.Fields)
                {
                    FindChannels(field.Type, channels);
                }
                break;
            case DefinedType { Definition: CasesDefinition cases }:
                foreach (WitCase @case in cases.Cases)
                {
                    FindChannels(@case.Type, channels);
                }
                break;
        }
    }
}