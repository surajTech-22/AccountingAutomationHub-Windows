using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace AccountingAutomationHub.Infrastructure.Tally;

public sealed record TallyVoucherDeleteItem(
    DateTime Date,
    string VoucherType,
    string MasterId);

/// <summary>
/// Builds Tally ERP 9 / Prime XML DELETE requests for vouchers proven to be
/// exclusively created by AAH whose owning AAH source record has been deleted.
/// Every DELETE is strictly bound by exact live MASTERID.
/// </summary>
public static class TallyVoucherDeleteXmlBuilder
{
    public static string Build(
        string companyName,
        IReadOnlyCollection<TallyVoucherDeleteItem> vouchers)
    {
        ArgumentNullException.ThrowIfNull(vouchers);
        var builder = new StringBuilder();
        TallyExcelParityXmlWriter.BeginErp9DataImport(builder, companyName, "Vouchers");
        foreach (var voucher in vouchers)
        {
            var masterId = (voucher.MasterId ?? string.Empty).Trim();
            var voucherType = (voucher.VoucherType ?? string.Empty).Trim();
            builder.AppendLine("      <TALLYMESSAGE>");
            builder.Append("        <VOUCHER DATE=\"")
                .Append(voucher.Date.ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture))
                .Append("\" TAGNAME=\"MASTER ID\" TAGVALUE=\"")
                .Append(XmlExact(masterId))
                .Append("\" ACTION=\"Delete\" VCHTYPE=\"")
                .Append(XmlExact(voucherType))
                .AppendLine("\">");
            AppendTag(builder, "DATE", voucher.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            AppendTag(builder, "VOUCHERTYPENAME", voucherType);
            builder.AppendLine("        </VOUCHER>");
            builder.AppendLine("      </TALLYMESSAGE>");
        }
        TallyExcelParityXmlWriter.EndErp9DataImport(builder);
        return builder.ToString();
    }

    private static void AppendTag(StringBuilder builder, string tag, string value)
    {
        builder.Append("          <").Append(tag).Append('>')
            .Append(XmlExact(value.Trim()))
            .Append("</").Append(tag).AppendLine(">");
    }

    private static string XmlExact(string value)
    {
        var builder = new StringBuilder(value.Length + 16);
        foreach (var ch in value)
        {
            builder.Append(ch switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&apos;",
                '\r' => "&#13;",
                '\n' => "&#10;",
                _ => ch.ToString()
            });
        }
        return builder.ToString();
    }
}

public static class TallyVoucherDeleteXmlValidator
{
    public static void Validate(
        string xml,
        string expectedCompanyName,
        IReadOnlyList<TallyVoucherDeleteItem> expected)
    {
        var document = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        var request = document.Root?.Element("HEADER")?.Element("TALLYREQUEST")?.Value.Trim() ?? string.Empty;
        var id = document.Root?.Element("HEADER")?.Element("ID")?.Value.Trim() ?? string.Empty;
        if (!request.Contains("IMPORT", StringComparison.OrdinalIgnoreCase) ||
            !id.Equals("Vouchers", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Tally AAH-exclusive voucher DELETE XML must be a Vouchers import.");

        var company = document.Descendants("SVCURRENTCOMPANY").FirstOrDefault()?.Value.Trim() ?? string.Empty;
        if (!company.Equals(expectedCompanyName.Trim(), StringComparison.Ordinal))
            throw new InvalidOperationException("Tally AAH-exclusive voucher DELETE XML company does not match the linked live company.");

        var vouchers = document.Descendants("VOUCHER").ToArray();
        if (vouchers.Length != expected.Count)
            throw new InvalidOperationException($"Tally AAH-exclusive voucher DELETE count mismatch. Expected {expected.Count}, found {vouchers.Length}.");

        for (var index = 0; index < vouchers.Length; index++)
        {
            var voucher = vouchers[index];
            var item = expected[index];
            var expectedMasterId = (item.MasterId ?? string.Empty).Trim();
            var expectedVoucherType = (item.VoucherType ?? string.Empty).Trim();
            if (expectedMasterId.Length == 0)
                throw new InvalidOperationException($"AAH voucher DELETE {index + 1} has no MASTERID.");
            if (expectedVoucherType.Length == 0)
                throw new InvalidOperationException($"AAH voucher DELETE {index + 1} has no Voucher Type.");

            var action = Attribute(voucher, "ACTION");
            if (!action.Equals("Delete", StringComparison.OrdinalIgnoreCase) ||
                !Attribute(voucher, "TAGNAME").Equals("MASTER ID", StringComparison.OrdinalIgnoreCase) ||
                !Attribute(voucher, "TAGVALUE").Equals(expectedMasterId, StringComparison.Ordinal))
                throw new InvalidOperationException($"AAH voucher DELETE {index + 1} is not bound to its exact live MASTERID.");

            var date = voucher.Element("DATE")?.Value.Trim() ?? string.Empty;
            if (!date.Equals(item.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture), StringComparison.Ordinal))
                throw new InvalidOperationException($"AAH voucher DELETE {index + 1} DATE changed before send.");

            var voucherType = voucher.Element("VOUCHERTYPENAME")?.Value.Trim() ?? string.Empty;
            if (!voucherType.Equals(expectedVoucherType, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"AAH voucher DELETE {index + 1} Voucher Type changed before send.");
        }
    }

    private static string Attribute(XElement element, string name) =>
        element.Attributes().FirstOrDefault(attribute =>
            attribute.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value.Trim() ?? string.Empty;
}
