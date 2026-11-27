using System.Collections.Immutable;

namespace Jalium.Works.Pdf;

public enum PdfFormFieldKind { Text, CheckBox, Radio, Choice, PushButton, Signature, Unsupported }

public sealed record PdfFormChoice(string Value, string Label);

/// <summary>Identifies the page and the normalized rectangle of a visible field widget.</summary>
public sealed record PdfFormWidget(int PageNumber, PdfAnnotationBox Bounds);

public sealed record PdfFormField(string Name, string Label, PdfFormFieldKind Kind, ImmutableArray<string> Values,
    ImmutableArray<PdfFormChoice> Choices, ImmutableArray<PdfFormWidget> Widgets, bool CanFill, bool IsRequired,
    bool IsMultiline, bool AllowsMultiple, bool AllowsCustomValue, int? MaxLength, string? Restriction);

public sealed record PdfFormReport(ImmutableArray<PdfFormField> Fields, bool HasXfa, bool HasSignatures,
    ImmutableArray<string> Notices);

/// <summary>Replaces the named field's values. An empty array clears an optional field or turns a checkbox off.</summary>
public sealed record PdfFormEdit(string Name, ImmutableArray<string> Values);
