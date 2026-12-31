using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;

namespace Hotspot;

/// <summary>
/// SAML 2.0 identity provider for the gateway's captive portal: only the browser-post web SSO profile.
/// The gateway never connects to this server; the guest's browser carries request and response.
/// </summary>
public sealed class Saml(HotspotOptions options)
{
    private const string P = "urn:oasis:names:tc:SAML:2.0:protocol", A = "urn:oasis:names:tc:SAML:2.0:assertion";
    private readonly X509Certificate2 _certificate = X509Certificate2.CreateFromPemFile("/certs/idp.crt", "/certs/idp.key");

    public string EntityId => options.PublicUrl + "/saml/metadata";

    /// <summary>Accepts requests of configured gateways only, so a response cannot be sent anywhere else.</summary>
    public Visit? ReadRequest(string? encoded, string? relayState, string? clientAddress)
    {
        if (encoded is not { Length: > 0 and < 16_384 } || relayState?.Length > 8_192) return null;
        try
        {
            using var inflated = new DeflateStream(new MemoryStream(Convert.FromBase64String(encoded)), CompressionMode.Decompress);
            var buffer = new byte[65_536];
            var length = inflated.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (length == buffer.Length) return null;
            var root = Load(new MemoryStream(buffer, 0, length)).DocumentElement!;
            var id = root.GetAttribute("ID");
            var issuer = root.GetElementsByTagName("Issuer", A)[0]?.InnerText.Trim() ?? "";
            if (root.LocalName != "AuthnRequest" || root.NamespaceURI != P || id.Length is 0 or > 200) return null;
            var acs = root.GetAttribute("AssertionConsumerServiceURL");
            var gateway = options.Gateways.Where(g => g.Kind == Gateway.FortiGate).Select(g => g.Origin).FirstOrDefault(o => Same(issuer, o + "/saml/metadata") && (acs == "" || Same(acs, o + "/saml/login")));
            if (gateway is null) return null;
            return new Visit(acs == "" ? gateway + "/saml/login" : acs, id, null, null, null, Audience: issuer, Relay: relayState, Nas: clientAddress);
        }
        catch (Exception e) when (e is FormatException or InvalidDataException or XmlException) { return null; }
    }

    private static bool Same(string a, string b) => a.TrimEnd('/').Equals(b, StringComparison.OrdinalIgnoreCase);

    public string Respond(Visit visit, string user, string group)
    {
        var now = DateTime.UtcNow;
        string Time(DateTime t) => t.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var assertionId = "_" + Guid.NewGuid().ToString("N");
        var responseId = "_" + Guid.NewGuid().ToString("N");
        var text = new StringBuilder();
        using (var x = XmlWriter.Create(text, new XmlWriterSettings { OmitXmlDeclaration = true }))
        {
            void Attribute(string name, string value)
            {
                x.WriteStartElement("saml", "Attribute", A);
                x.WriteAttributeString("Name", name);
                x.WriteAttributeString("NameFormat", "urn:oasis:names:tc:SAML:2.0:attrname-format:basic");
                x.WriteElementString("saml", "AttributeValue", A, value);
                x.WriteEndElement();
            }
            void Status()
            {
                x.WriteStartElement("samlp", "Status", P);
                x.WriteStartElement("samlp", "StatusCode", P);
                x.WriteAttributeString("Value", "urn:oasis:names:tc:SAML:2.0:status:Success");
                x.WriteEndElement();
                x.WriteEndElement();
            }
            x.WriteStartElement("samlp", "Response", P);
            x.WriteAttributeString("ID", responseId);
            x.WriteAttributeString("Version", "2.0");
            x.WriteAttributeString("IssueInstant", Time(now));
            x.WriteAttributeString("Destination", visit.Post);
            x.WriteAttributeString("InResponseTo", visit.Magic);
            x.WriteElementString("saml", "Issuer", A, EntityId);
            Status();
            x.WriteStartElement("saml", "Assertion", A);
            x.WriteAttributeString("ID", assertionId);
            x.WriteAttributeString("Version", "2.0");
            x.WriteAttributeString("IssueInstant", Time(now));
            x.WriteElementString("saml", "Issuer", A, EntityId);
            x.WriteStartElement("saml", "Subject", A);
            x.WriteStartElement("saml", "NameID", A);
            x.WriteAttributeString("Format", "urn:oasis:names:tc:SAML:1.1:nameid-format:unspecified");
            x.WriteString(user);
            x.WriteEndElement();
            x.WriteStartElement("saml", "SubjectConfirmation", A);
            x.WriteAttributeString("Method", "urn:oasis:names:tc:SAML:2.0:cm:bearer");
            x.WriteStartElement("saml", "SubjectConfirmationData", A);
            x.WriteAttributeString("InResponseTo", visit.Magic);
            x.WriteAttributeString("NotOnOrAfter", Time(now.AddMinutes(5)));
            x.WriteAttributeString("Recipient", visit.Post);
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteStartElement("saml", "Conditions", A);
            x.WriteAttributeString("NotBefore", Time(now.AddMinutes(-2)));
            x.WriteAttributeString("NotOnOrAfter", Time(now.AddMinutes(5)));
            x.WriteStartElement("saml", "AudienceRestriction", A);
            x.WriteElementString("saml", "Audience", A, visit.Audience);
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteStartElement("saml", "AuthnStatement", A);
            x.WriteAttributeString("AuthnInstant", Time(now));
            x.WriteAttributeString("SessionIndex", assertionId);
            x.WriteStartElement("saml", "AuthnContext", A);
            x.WriteElementString("saml", "AuthnContextClassRef", A, "urn:oasis:names:tc:SAML:2.0:ac:classes:PasswordProtectedTransport");
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteStartElement("saml", "AttributeStatement", A);
            Attribute("username", user);
            Attribute("group", group);
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteEndElement();
        }

        var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        document.LoadXml(text.ToString());
        var assertion = (XmlElement)document.GetElementsByTagName("Assertion", A)[0]!;
        // Both, inside first: FortiOS can demand it (require-signed-resp-and-asrt), and some builds always do.
        Sign(assertion, assertionId);
        Sign(document.DocumentElement!, responseId);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(document.OuterXml));
    }

    private void Sign(XmlElement element, string id)
    {
        using var key = _certificate.GetRSAPrivateKey()!;
        var signed = new SignedXml(element) { SigningKey = key };
        signed.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;
        signed.SignedInfo.SignatureMethod = SignedXml.XmlDsigRSASHA256Url;
        var reference = new Reference("#" + id) { DigestMethod = SignedXml.XmlDsigSHA256Url };
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(new XmlDsigExcC14NTransform());
        signed.AddReference(reference);
        signed.KeyInfo = new KeyInfo();
        signed.KeyInfo.AddClause(new KeyInfoX509Data(_certificate));
        signed.ComputeSignature();
        // The schema wants the signature directly after the issuer.
        element.InsertAfter(element.OwnerDocument.ImportNode(signed.GetXml(), true), element.FirstChild);
    }

    public string Metadata() => $"""
        <?xml version="1.0"?>
        <EntityDescriptor xmlns="urn:oasis:names:tc:SAML:2.0:metadata" entityID="{EntityId}"><IDPSSODescriptor protocolSupportEnumeration="{P}">
        <KeyDescriptor use="signing"><KeyInfo xmlns="http://www.w3.org/2000/09/xmldsig#"><X509Data><X509Certificate>{Convert.ToBase64String(_certificate.RawData)}</X509Certificate></X509Data></KeyInfo></KeyDescriptor>
        <SingleSignOnService Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-Redirect" Location="{options.PublicUrl}/saml/sso"/>
        </IDPSSODescriptor></EntityDescriptor>
        """;

    public static XmlDocument Load(Stream xml)
    {
        using var reader = XmlReader.Create(xml, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        document.Load(reader);
        return document;
    }
}
