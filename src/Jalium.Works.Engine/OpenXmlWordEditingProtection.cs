using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static TextEditingProtection? ReadWordEditingProtection(XElement? settings, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (settings is null) return null;
        var elements = settings.Descendants(settings.Name.Namespace + "documentProtection").Take(2).ToArray();
        if (elements.Length == 0) return null;
        if (elements.Length > 1 || elements[0].Parent != settings)
            throw new InvalidDataException("原生编辑限制重复或位于无法确定的备用设置中。");
        var element = elements[0];
        string raw = element.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
        if (raw.Length > 16_384)
            throw new InvalidDataException("原生编辑限制超出支持容量。");
        TextContentControls.ReadNative(raw, "documentProtection");
        var protection = ReadNativeEditingProtection(element, raw);
        if (protection.Mode == TextEditingMode.Unsupported)
            notices.Add(new CompatibilityNotice("DOC-EDIT-PROTECTION-NATIVE", part, CompatibilityImpact.Information,
                "原生编辑限制已保留。启用期间未识别的规则会阻止编辑。"));
        else if (protection.RequiresNativeUnlock)
            notices.Add(new CompatibilityNotice("DOC-EDIT-PROTECTION-PASSWORD", part, CompatibilityImpact.Information,
                protection.CanVerifyPassword ? "原生密码保护已保留。可在编辑限制窗格输入密码后解除。" :
                    "原生密码保护已保留。当前版本无法验证其校验格式。"));
        return protection;
    }

    internal static TextEditingProtection ReadNativeEditingProtection(XElement element, string raw)
    {
        var ns = element.Name.Namespace;
        string? mode = element.Attribute(ns + "edit")?.Value;
        string? enforcement = element.Attribute(ns + "enforcement")?.Value;
        string? formatting = element.Attribute(ns + "formatting")?.Value;
        bool malformed = element.HasElements || enforcement is not (null or "0" or "false" or "off" or "1" or "true" or "on") ||
            formatting is not (null or "0" or "false" or "off" or "1" or "true" or "on");
        bool enforced = enforcement is not (null or "0" or "false" or "off");
        bool formatted = formatting is not (null or "0" or "false" or "off");
        return new(malformed ? TextEditingMode.Unsupported : mode switch
        {
            null or "none" => TextEditingMode.None,
            "readOnly" => TextEditingMode.ReadOnly,
            "forms" => TextEditingMode.FillForms,
            "comments" => TextEditingMode.Comments,
            "trackedChanges" => TextEditingMode.TrackedChanges,
            _ => TextEditingMode.Unsupported
        }, enforced, formatted, raw);
    }

    internal static bool HasWordEditingPasswordMetadata(XElement element) =>
        element.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && IsWordEditingPasswordAttribute(attribute.Name.LocalName));

    private static bool IsWordEditingPasswordAttribute(string name) => name is
        "algorithmName" or "hashValue" or "saltValue" or "spinCount" or
        "cryptProviderType" or "cryptProvider" or "cryptAlgorithmClass" or "cryptAlgorithmType" or "cryptAlgorithmSid" or
        "cryptSpinCount" or "hash" or "salt" or "password" or "unprotectPassword" or
        "algIdExt" or "algIdExtSource" or "cryptProviderTypeExt" or "cryptProviderTypeExtSource";

    internal static WordEditingProtectionKey? ReadWordEditingPassword(XElement element)
    {
        var ns = element.Name.Namespace;
        var attributes = element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration &&
            IsWordEditingPasswordAttribute(attribute.Name.LocalName)).ToArray();
        if (attributes.Length == 0 || attributes.Any(attribute => attribute.Name.Namespace != ns ||
            attribute.Name.LocalName is "password" or "unprotectPassword" or "algIdExt" or "algIdExtSource" or
                "cryptProviderTypeExt" or "cryptProviderTypeExtSource" or "cryptProvider"))
            return null;

        bool legacy = attributes.All(attribute => attribute.Name.LocalName is not ("algorithmName" or "hashValue" or "saltValue" or "spinCount"));
        if (!legacy && attributes.Any(attribute => attribute.Name.LocalName is not ("algorithmName" or "hashValue" or "saltValue" or "spinCount")))
            return null;
        if (legacy && (element.Name.NamespaceName == StrictWordNamespace ||
            Value("cryptAlgorithmClass") is not (null or "hash") || Value("cryptAlgorithmType") is not (null or "typeAny") ||
            Value("cryptProviderType") is not (null or "rsaAES" or "rsaFull")))
            return null;

        string? algorithm = legacy ? Value("cryptAlgorithmSid") switch
        {
            "4" => "SHA-1",
            "12" => "SHA-256",
            "13" => "SHA-384",
            "14" => "SHA-512",
            _ => null
        } : Value("algorithmName");
        string? salt = Value(legacy ? "salt" : "saltValue");
        string? hash = Value(legacy ? "hash" : "hashValue");
        if (algorithm is null || salt is null || hash is null ||
            !int.TryParse(Value(legacy ? "cryptSpinCount" : "spinCount"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int iterations))
            return null;
        var key = new WordEditingProtectionKey(algorithm, iterations, salt, hash, legacy);
        return key.IsValid ? key : null;

        string? Value(string name) => element.Attribute(ns + name)?.Value;
    }

    private static XElement? WriteWordEditingProtection(TextEditingProtection? protection)
    {
        if (protection is null) return null;
        if (protection.NativeMarkup is { } raw)
            return NormalizeWordNamespace(TextContentControls.ReadNative(raw, "documentProtection"));
        return new XElement(W + "documentProtection",
            new XAttribute(W + "edit", protection.Mode switch
            {
                TextEditingMode.ReadOnly => "readOnly",
                TextEditingMode.FillForms => "forms",
                TextEditingMode.Comments => "comments",
                TextEditingMode.TrackedChanges => "trackedChanges",
                _ => "none"
            }),
            new XAttribute(W + "enforcement", protection.Enforced ? "1" : "0"),
            protection.RestrictFormatting ? new XAttribute(W + "formatting", "1") : null,
            protection.PasswordKey is { } password ? WriteWordEditingPassword(password) : null);
    }

    private static XAttribute[] WriteWordEditingPassword(WordEditingProtectionKey key)
    {
        if (!key.Legacy)
            return
            [
                new(W + "algorithmName", key.Algorithm),
                new(W + "hashValue", key.Hash),
                new(W + "saltValue", key.Salt),
                new(W + "spinCount", key.SpinCount)
            ];
        int algorithm = key.Algorithm switch
        {
            "SHA-1" => 4,
            "SHA-256" => 12,
            "SHA-384" => 13,
            "SHA-512" => 14,
            _ => throw new InvalidDataException("不支持该编辑限制校验算法。")
        };
        return
        [
            new(W + "cryptProviderType", algorithm == 4 ? "rsaFull" : "rsaAES"),
            new(W + "cryptAlgorithmClass", "hash"),
            new(W + "cryptAlgorithmType", "typeAny"),
            new(W + "cryptAlgorithmSid", algorithm),
            new(W + "cryptSpinCount", key.SpinCount),
            new(W + "hash", key.Hash),
            new(W + "salt", key.Salt)
        ];
    }

    private sealed class WordPermissionReader(PackageReader package, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        private readonly Dictionary<string, TextEditableRange> _opens = new(StringComparer.Ordinal);
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly HashSet<string> _invalid = new(StringComparer.Ordinal);
        private readonly List<(string NativeId, TextEditableRange Range)> _ranges = [];
        private bool _loss;

        internal void Mark(XElement marker, Guid paragraph, int offset)
        {
            XNamespace ns = marker.Name.Namespace;
            string? nativeId = marker.Attribute(ns + "id")?.Value;
            if (nativeId is not { Length: > 0 and <= 40 } ||
                !int.TryParse(nativeId, NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id < 0 ||
                _seen.Count >= TextEditingProtectionPolicy.MaximumRanges && !_seen.Contains(nativeId))
            {
                _loss = true;
                return;
            }
            var point = new TextRangePoint(paragraph, offset);
            if (marker.Name.LocalName == "permStart")
            {
                string? group = marker.Attribute(ns + "edGrp")?.Value;
                string? editor = marker.Attribute(ns + "ed")?.Value;
                if (!_seen.Add(nativeId) || group?.Length > 128 || editor?.Length > 1024 ||
                    !ReadColumn(marker, ns + "colFirst", out int? first) || !ReadColumn(marker, ns + "colLast", out int? last) ||
                    first > last || marker.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration &&
                        (attribute.Name.Namespace != ns || attribute.Name.LocalName is not ("id" or "edGrp" or "ed" or "colFirst" or "colLast"))))
                {
                    _loss = true;
                    _invalid.Add(nativeId);
                    return;
                }
                _opens[nativeId] = new TextEditableRange(package.Identity(PermissionKey(nativeId)), point, point, group, editor, first, last);
            }
            else if (_opens.Remove(nativeId, out var range) && !marker.Attributes().Any(attribute =>
                !attribute.IsNamespaceDeclaration && attribute.Name != ns + "id"))
                _ranges.Add((nativeId, range with { End = point }));
            else
            {
                _invalid.Add(nativeId);
                _loss = true;
            }
        }

        internal ImmutableArray<TextEditableRange> Complete(TextDocument document)
        {
            if (_loss || _opens.Count != 0)
                notices.Add(Loss("DOC-EDIT-RANGE-NATIVE", part, "部分原生权限区域的标记无效或超出容量，编辑时不会授予这些权限。"));
            var order = TextEditingProtectionPolicy.ParagraphMap(document);
            var ranges = _ranges.Where(item => !_invalid.Contains(item.NativeId)).Select(item => item.Range)
                .OrderBy(range => order[range.Start.ParagraphId].Index).ThenBy(range => range.Start.Offset).ToImmutableArray();
            if (ranges.Any(range => !range.GrantsEveryone || order[range.Start.ParagraphId].Index != order[range.End.ParagraphId].Index) &&
                document.EditingProtection?.IsActive == true)
                notices.Add(new CompatibilityNotice("DOC-EDIT-RANGE-SCOPE", part, CompatibilityImpact.Information,
                    "指定人员和表格列的权限已保留。编辑时仅采用正文中对所有人开放的区域。"));
            return ranges;
        }

        private static bool ReadColumn(XElement element, XName name, out int? value)
        {
            value = null;
            if (element.Attribute(name) is not { } attribute) return true;
            if (!int.TryParse(attribute.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int number)) return false;
            value = number;
            return true;
        }
    }

    private sealed class WordPermissionWriter(PackageWriter package, TextDocument document)
    {
        private readonly ILookup<Guid, (TextRangePoint Point, XElement Marker)> _marks = document.EditableRanges
            .SelectMany((range, ordinal) => Markers(range, ordinal, package)).ToLookup(mark => mark.Point.ParagraphId);

        internal IEnumerable<int> Cuts(Guid paragraph) => _marks[paragraph].Select(mark => mark.Point.Offset);

        internal void Append(XElement owner, Guid paragraph, int offset)
        {
            foreach (var mark in _marks[paragraph].Where(mark => mark.Point.Offset == offset))
                owner.Add(mark.Marker);
        }

        private static IEnumerable<(TextRangePoint Point, XElement Marker)> Markers(TextEditableRange range, int ordinal, PackageWriter package)
        {
            string id = ordinal.ToString(CultureInfo.InvariantCulture);
            package.Identity(PermissionKey(id), range.Id);
            yield return (range.Start, new XElement(W + "permStart", new XAttribute(W + "id", id),
                Attribute("edGrp", range.Group), Attribute("ed", range.Editor), Attribute("colFirst", range.FirstColumn),
                Attribute("colLast", range.LastColumn)));
            yield return (range.End, new XElement(W + "permEnd", new XAttribute(W + "id", id)));
        }

        private static XAttribute? Attribute(string name, object? value) => value is null ? null : new XAttribute(W + name, value);
    }

    private static string PermissionKey(string id) => $"permission:{id}";
}
