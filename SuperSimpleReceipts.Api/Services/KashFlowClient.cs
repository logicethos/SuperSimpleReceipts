using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using System.Linq;

namespace SuperSimpleReceipts.Api.Services
{
    public class KashFlowClient
    {
        private readonly string _username;
        private readonly string _password;
        private readonly string _wsdlUrl;
        private readonly HttpClient _httpClient;

        public KashFlowClient(string username, string password, string wsdlUrl = "https://securedwebapp.com/api/service.asmx")
        {
            _username = username;
            _password = password;
            _wsdlUrl = wsdlUrl;
            _httpClient = new HttpClient();
        }

        private async Task<XDocument> SoapRequestAsync(string methodName, string bodyContent)
        {
            var escapedUsername = System.Security.SecurityElement.Escape(_username);
            var escapedPassword = System.Security.SecurityElement.Escape(_password);

            Console.WriteLine($"📡 KashFlow: Sending {methodName} request...");

            var soapEnvelope = $@"<?xml version=""1.0"" encoding=""utf-8""?>
<soap:Envelope xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance"" xmlns:xsd=""http://www.w3.org/2001/XMLSchema"" xmlns:soap=""http://schemas.xmlsoap.org/soap/envelope/"">
  <soap:Body>
    <{methodName} xmlns=""KashFlow"">
      <UserName>{escapedUsername}</UserName>
      <Password>{escapedPassword}</Password>
      {bodyContent}
    </{methodName}>
  </soap:Body>
</soap:Envelope>";

            var content = new StringContent(soapEnvelope, Encoding.UTF8, "text/xml");
            content.Headers.Remove("SOAPAction"); 
            content.Headers.Add("SOAPAction", $"\"KashFlow/{methodName}\"");

            var response = await _httpClient.PostAsync(_wsdlUrl, content);
            var responseString = await response.Content.ReadAsStringAsync();
            
            Console.WriteLine($"DEBUG: KashFlow Response Body: {responseString}");

            if (!response.IsSuccessStatusCode)
            {
                Console.WriteLine($"❌ KashFlow: {methodName} failed with {response.StatusCode}");
                throw new Exception($"SOAP Error: {response.StatusCode}\n{responseString}");
            }

            Console.WriteLine($"✅ KashFlow: {methodName} success.");
            return XDocument.Parse(responseString);
        }

        public async Task<List<dynamic>> GetSuppliersAsync()
        {
            var doc = await SoapRequestAsync("GetSuppliers", "");
            XNamespace ns = "KashFlow";
            
            return doc.Descendants(ns + "Supplier")
                .Select(s => new {
                    SupplierID = int.Parse(s.Element(ns + "SupplierID")?.Value ?? "0"),
                    Name = s.Element(ns + "Name")?.Value,
                    Code = s.Element(ns + "Code")?.Value,
                    DefaultNominalCode = int.Parse(s.Element(ns + "DefaultNominalCode")?.Value ?? "0")
                })
                .Cast<dynamic>()
                .ToList();
        }

        public async Task<List<dynamic>> GetNominalCodesAsync()
        {
            var doc = await SoapRequestAsync("GetNominalCodes", "");
            XNamespace ns = "KashFlow";
            
            return doc.Descendants(ns + "NominalCode")
                .Select(n => new {
                    ID = int.Parse(n.Element(ns + "ID")?.Value ?? n.Element(ns + "id")?.Value ?? "0"),
                    Code = n.Element(ns + "Code")?.Value,
                    Name = n.Element(ns + "Name")?.Value
                })
                .Cast<dynamic>()
                .ToList();
        }

        public async Task<List<dynamic>> GetVATRatesAsync()
        {
            var doc = await SoapRequestAsync("GetVATRates", "");
            XNamespace ns = "KashFlow";
            
            return doc.Descendants(ns + "BasicDataset")
                .Select(v => new {
                    ID = int.Parse(v.Element(ns + "ID")?.Value ?? "0"),
                    Name = v.Element(ns + "Name")?.Value,
                    Rate = decimal.Parse(v.Element(ns + "Value")?.Value ?? "0")
                })
                .Cast<dynamic>()
                .ToList();
        }

        public async Task<List<dynamic>> GetCurrenciesAsync()
        {
            var doc = await SoapRequestAsync("GetCurrencies", "");
            XNamespace ns = "KashFlow";
            
            var items = doc.Descendants(ns + "Currencies").ToList();
            Console.WriteLine($"🔍 KashFlow: Found {items.Count} currencies.");

            return items
                .Select(c => new {
                    ID = int.Parse(c.Element(ns + "CurrencyId")?.Value ?? c.Element(ns + "CurrencyID")?.Value ?? "0"),
                    Code = c.Element(ns + "CurrencyCode")?.Value,
                    Name = c.Element(ns + "CurrencyCode")?.Value // KashFlow doesn't return a separate Name field in this call
                })
                .Cast<dynamic>()
                .ToList();
        }

        public async Task<int> InsertSupplierAsync(string name, string code = "", string vat = "", string email = "", string address = "", string website = "", string telephone = "", string postcode = "", int currencyId = 0, int nominalId = 0)
        {
            // KashFlow InsertSupplier expects <supl> with Name/Code (not SupplierName/SupplierCode).
            // DefaultNominalCode is not part of this SOAP type; local learning stores the preferred nominal.
            string E(string? v) => System.Security.SecurityElement.Escape(v ?? "") ?? "";
            var body = $@"
                <supl>
                    <SupplierID>0</SupplierID>
                    <Code>{E(code)}</Code>
                    <Name>{E(name)}</Name>
                    <Contact></Contact>
                    <Mobile></Mobile>
                    <Fax></Fax>
                    <Address1>{E(address)}</Address1>
                    <Address2></Address2>
                    <Address3></Address3>
                    <Address4></Address4>
                    <PostCode>{E(postcode)}</PostCode>
                    <Telephone>{E(telephone)}</Telephone>
                    <Website>{E(website)}</Website>
                    <Email>{E(email)}</Email>
                    <EC>0</EC>
                    <VATNumber>{E(vat)}</VATNumber>
                    <Notes></Notes>
                    <CurrencyID>{currencyId}</CurrencyID>
                    <PaymentTerms>30</PaymentTerms>
                </supl>";
            
            var doc = await SoapRequestAsync("InsertSupplier", body);
            XNamespace ns = "KashFlow";
            var status = doc.Descendants(ns + "Status").FirstOrDefault()?.Value;
            var detail = doc.Descendants(ns + "StatusDetail").FirstOrDefault()?.Value;
            var result = doc.Descendants(ns + "InsertSupplierResult").FirstOrDefault()?.Value;

            if (!string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(result, out var id) || id <= 0)
            {
                throw new Exception(string.IsNullOrWhiteSpace(detail)
                    ? $"KashFlow InsertSupplier failed (Status={status ?? "unknown"}, Result={result ?? "null"})."
                    : detail);
            }

            _ = nominalId; // reserved for callers that also persist local SupplierDefaults
            return id;
        }

        public async Task<int> InsertReceiptAsync(dynamic receipt)
        {
            if (receipt == null) return -1;
            
            XNamespace ns = "KashFlow";
            XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
            var linesXml = new StringBuilder();
            
            decimal netTotal = 0;
            decimal vatTotal = 0;

            // Handle JObject access explicitly
            var lines = receipt["lines"] ?? receipt["Lines"];
            if (lines != null)
            {
                foreach(var line in lines) {
                    decimal lineNet = (decimal)(line["unit_net"] ?? line["UnitNet"] ?? 0);
                    decimal lineVat = (decimal)(line["vat_total"] ?? line["VatAmount"] ?? 0);
                    
                    netTotal += lineNet;
                    vatTotal += lineVat;

                    linesXml.Append($@"
                        <anyType xsi:type=""ReceiptLine2"">
                            <Quantity>1</Quantity>
                            <Description>{System.Security.SecurityElement.Escape((string)(line["description"] ?? line["Description"] ?? ""))}</Description>
                            <Rate>{lineNet}</Rate>
                            <ChargeType>{(int)(line["nominal_code_id"] ?? line["ChargeType"] ?? 5000)}</ChargeType>
                            <VatRate>{(decimal)(line["vat_rate_percentage"] ?? 0)}</VatRate>
                            <VatAmount>{(decimal)(line["vat_total"] ?? line["VatAmount"] ?? 0)}</VatAmount>
                        </anyType>");
                }
            }

            if (netTotal == 0) netTotal = (decimal)(receipt["net_total"] ?? receipt["NetAmount"] ?? 0);
            if (vatTotal == 0) vatTotal = (decimal)(receipt["vat_total"] ?? receipt["VATAmount"] ?? 0);

            // Format date strictly to YYYY-MM-DD
            string rawDate = (string)(receipt["date"] ?? receipt["Date"]);
            string formattedDate = DateTime.TryParse(rawDate, out var dt) ? dt.ToString("yyyy-MM-dd") : rawDate;

            var body = $@"
                <Receipt>
                    <ReceiptDBId>0</ReceiptDBId>
                    <ReceiptNumber>0</ReceiptNumber>
                    <ReceiptDate>{formattedDate}</ReceiptDate>
                    <SupplierId>{(int)(receipt["supplier_id"] ?? receipt["SupplierId"] ?? receipt["SupplierID"] ?? 0)}</SupplierId>
                    <SupplierReference>{System.Security.SecurityElement.Escape((string)(receipt["reference"] ?? receipt["Reference"] ?? ""))}</SupplierReference>
                    <CurrencyCode>{(string)(receipt["currency_code"] ?? receipt["CurrencyCode"] ?? "GBP")}</CurrencyCode>
                    <NetAmount>{netTotal}</NetAmount>
                    <VATAmount>{vatTotal}</VATAmount>
                    <Lines xmlns:xsi=""{xsi.NamespaceName}"">
                        {linesXml}
                    </Lines>
                </Receipt>";

            Console.WriteLine($"📡 KashFlow: Sending InsertReceipt2 (Net: {netTotal}, VAT: {vatTotal}, Currency: {receipt["currency_code"] ?? "GBP"})");

            var doc = await SoapRequestAsync("InsertReceipt2", body);
            var result = doc.Descendants(ns + "InsertReceipt2Result").FirstOrDefault()?.Value;
            return int.TryParse(result, out var id) ? id : -1;
        }
    }
}
