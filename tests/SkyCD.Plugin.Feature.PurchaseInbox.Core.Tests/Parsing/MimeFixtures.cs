using System.Text;

namespace SkyCD.Plugin.Feature.PurchaseInbox.Core.Tests.Parsing;

internal static class MimeFixtures
{
    internal const string Receipt = "Invoice # INV-123\nSeller: Acme Software\nOrder # ORD-456\nProduct: Editor Pro\nTotal: USD 49.00\nPayment received";
    internal static byte[] Message(string body = Receipt, string? id = "receipt@acme.test", string? html = null,
        params (string Name, byte[] Bytes)[] attachments)
    {
        var result = new StringBuilder("From: Acme <orders@acme.test>\r\nTo: user@example.test\r\nDate: Wed, 01 Jan 2020 12:00:00 +0000\r\nSubject: Your documents\r\nMIME-Version: 1.0\r\n");
        if (id != null) result.AppendLine($"Message-ID: <{id}>");
        result.Append("Content-Type: multipart/mixed; boundary=outer\r\n\r\n--outer\r\n");
        if (html == null) result.Append("Content-Type: text/plain; charset=utf-8\r\n\r\n").Append(body);
        else result.Append("Content-Type: multipart/alternative; boundary=alternative\r\n\r\n--alternative\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n")
            .Append(body).Append("\r\n--alternative\r\nContent-Type: text/html; charset=utf-8\r\n\r\n").Append(html).Append("\r\n--alternative--");
        foreach (var (name, bytes) in attachments)
            result.Append("\r\n--outer\r\nContent-Type: application/pdf\r\nContent-Disposition: attachment; filename=\"")
                .Append(name).Append("\"\r\nContent-Transfer-Encoding: base64\r\n\r\n").Append(Convert.ToBase64String(bytes));
        result.Append("\r\n--outer--\r\n");
        return Encoding.UTF8.GetBytes(result.ToString());
    }

    // Synthetic PDF with exact xref offsets; no third-party fixture licensing or external files.
    internal static byte[] Pdf(string text, int pageCount = 1)
    {
        var content = "BT /F1 12 Tf 20 700 Td (" + text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)") + ") Tj ET";
        string[] objects = ["<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>", $"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}\nendstream"];
        var kids = "3 0 R " + string.Join(" ", Enumerable.Range(6, pageCount - 1).Select(i => $"{i} 0 R"));
        objects[1] = $"<< /Type /Pages /Kids [{kids}] /Count {pageCount} >>";
        objects = [.. objects, .. Enumerable.Repeat(objects[2], pageCount - 1)];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        { offsets.Add(pdf.Length); pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n"); }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
