using RudhraLekha.Contracts;
using RudhraLekha.Domain;

namespace RudhraLekha.Application;

/// <summary>Products and documents in a backup or an upgrade. Files made before D50 have neither.</summary>
public static partial class OfflineSnapshot
{
    private sealed partial class Reader
    {
        private const int MaxProducts = 5000;
        private const int MaxInvoices = 25000;

        private readonly Dictionary<Guid, Product> _products = [];
        private readonly Dictionary<Guid, Invoice> _invoices = [];

        private string? AddDocuments(MigrateOfflineCompanyRequest source, Company company)
        {
            var products = source.Products ?? [];
            var invoices = source.Invoices ?? [];
            if (!restore && (products.Count > MaxProducts || invoices.Count > MaxInvoices))
            {
                return "Offline snapshot exceeds migration size limits.";
            }

            foreach (var product in products)
            {
                if (AddProduct(product) is { } error) return error;
            }

            foreach (var invoice in invoices)
            {
                if (AddInvoice(invoice, company) is { } error) return error;
            }

            // Only now is every document known, whatever order the file has them in.
            var converted = new HashSet<Guid>();
            foreach (var invoice in _invoices.Values.OrderBy(i => i.Date).ThenBy(i => i.Id))
            {
                var proforma = invoice.SourceInvoiceId is { } id ? _invoices.GetValueOrDefault(id) : null;
                var fits = proforma is not null && proforma.Kind.IsProforma() && proforma.Kind.Converted() == invoice.Kind
                    && (!invoice.IsLive || (proforma.IsLive && converted.Add(proforma.Id)));
                invoice.SourceInvoiceId = fits ? proforma!.Id : null;
            }

            return NumberInvoices(company);
        }

        private string? AddProduct(MigrateProductDto? item)
        {
            if (item is null || item.Id == Guid.Empty || _products.ContainsKey(item.Id)) return "Duplicate or missing product id.";
            var request = new SaveProductRequest(item.Name, item.Unit, item.SaleRate, item.PurchaseRate, item.Taxable, item.IsActive,
                TrackStock: item.TrackStock, OpeningQuantity: item.OpeningQuantity, OpeningRate: item.OpeningRate, OpeningAsOf: item.OpeningAsOf);
            if (ProductChanges.Validate(request) is { Count: > 0 } errors) return $"Product '{item.Name}': {errors.First().Value[0]}";
            var product = new Product { Name = item.Name };
            ProductChanges.Apply(product, request);
            _products.Add(item.Id, Stamp(product, item.Id, item.IsDeleted));
            return null;
        }

        private string? AddInvoice(MigrateInvoiceDto? item, Company company)
        {
            // A device knows only the number between sending a document and downloading it again.
            if (item is { Invoice: not null, Number: { } known, FiscalYear: null, Sequence: null })
            {
                item = item with
                {
                    FiscalYear = FiscalYears.Of(item.Invoice.Date, company.Calendar, company.FiscalYearStartMonth),
                    Sequence = InvoiceRules.SequenceOf(known),
                };
            }

            if (item?.Invoice is null || item.Invoice.Id == Guid.Empty || _invoices.ContainsKey(item.Invoice.Id))
            {
                return "Duplicate or missing document id.";
            }

            var name = item.Number ?? item.Invoice.Id.ToString();
            var (invoice, errors) = InvoiceChanges.Read(companyId, item.Invoice);
            if (invoice is null) return $"Document {name}: {errors.First().Value[0]}";
            if (!TryParse<TransactionStatus>(item.Status, out var status)) return $"Document {name} has an unknown status.";
            if (!_accounts.TryGetValue(invoice.PartyId, out var party) || party.Type != AccountType.Party)
            {
                return $"Document {name} uses a party missing from this company.";
            }

            if (string.IsNullOrWhiteSpace(item.PartyName) || item.PartyName.Length > BookFieldLimits.Name
                || item.PartyAddress?.Length > BookFieldLimits.Address || item.PartyPan?.Length > BookFieldLimits.Pan)
            {
                return $"Document {name} has invalid party details.";
            }

            if (item.Number is not null && (item.Number.Length > BookFieldLimits.VoucherNo || item.FiscalYear is null
                || item.Sequence is not (> 0 and <= InvoiceRules.MaxSequence)))
            {
                return $"Document {name} has an invalid number.";
            }

            if (item.RegisteredTax is { } registeredTax && (!invoice.Kind.IsSale() || registeredTax is < 0 or > PostingRules.MaxAmount
                || decimal.Round(registeredTax, 2) != registeredTax))
            {
                return $"Document {name} has an invalid VAT amount.";
            }

            if (restore) invoice.Id = Guid.CreateVersion7();
            invoice.RegisteredTax = item.RegisteredTax;
            invoice.PartyId = party.Id;
            invoice.PartyName = item.PartyName;
            invoice.PartyAddress = item.PartyAddress;
            invoice.PartyPan = item.PartyPan;
            invoice.TaxClaimable = item.TaxClaimable;
            invoice.Status = status;
            if (item.Number is not null) (invoice.Number, invoice.FiscalYear, invoice.Sequence) = (item.Number, item.FiscalYear, item.Sequence);
            foreach (var line in invoice.Lines)
            {
                line.InvoiceId = invoice.Id;
                line.ProductId = line.ProductId is { } id ? _products.GetValueOrDefault(id)?.Id : null;
            }

            _invoices.Add(item.Invoice.Id, Stamp(invoice, invoice.Id, item.IsDeleted));
            return null;
        }

        /// <summary>Numbers must be unique. A provisional document from an online company's backup gets the next one.</summary>
        private string? NumberInvoices(Company company)
        {
            var last = new Dictionary<(InvoiceKind, int), int>();
            var used = new HashSet<(InvoiceKind, int, int)>();
            foreach (var invoice in _invoices.Values.Where(i => i.Number is not null))
            {
                var (year, sequence) = (invoice.FiscalYear!.Value, invoice.Sequence!.Value);
                if (!used.Add((invoice.Kind, year, sequence))) return $"Document number {invoice.Number} is used twice.";
                last[(invoice.Kind, year)] = Math.Max(last.GetValueOrDefault((invoice.Kind, year)), sequence);
            }

            foreach (var invoice in _invoices.Values.Where(i => i.Number is null).OrderBy(i => i.Date))
            {
                var year = FiscalYears.Of(invoice.Date, company.Calendar, company.FiscalYearStartMonth);
                var next = last[(invoice.Kind, year)] = last.GetValueOrDefault((invoice.Kind, year)) + 1;
                (invoice.FiscalYear, invoice.Sequence) = (year, next);
                invoice.Number = InvoiceRules.FormatNumber(invoice.Kind, year, company.FiscalYearStartMonth, next);
            }

            return null;
        }

        /// <summary>Ties an entry to its document, under the id every device would give it.</summary>
        private string? LinkToInvoice(Transaction entry, Guid originalId, Guid originalInvoiceId)
        {
            if (!_invoices.TryGetValue(originalInvoiceId, out var invoice)) return "An entry belongs to a document that is missing.";
            entry.InvoiceId = invoice.Id;
            entry.Id = InvoiceRules.EntryId(invoice.Id, entry.Type);
            entry.VoucherNo = invoice.Number!;
            entry.IsProvisionalNo = false;
            return restore || entry.Id == originalId ? null : "An entry of a document has an unexpected id.";
        }

        /// <summary>The entries carry the balances, so they must be exactly what each document posts.</summary>
        private string? CheckPostings(IEnumerable<Transaction> transactions)
        {
            var roles = _accounts.Values.ToDictionary(a => a.Id, a => a.Role);
            var entries = transactions.Where(t => t.InvoiceId is not null && t.CountsTowardBalance).ToLookup(t => t.InvoiceId!.Value);
            foreach (var invoice in _invoices.Values)
            {
                var expected = invoice.IsLive ? InvoiceRules.PostingsOf(invoice) : [];
                var matches = expected.Count == entries[invoice.Id].Count() && expected.All(p => entries[invoice.Id].Any(t =>
                {
                    var (party, account) = invoice.Kind.IsSale() ? (t.ToAccountId, t.FromAccountId) : (t.FromAccountId, t.ToAccountId);
                    return t.Type == p.Type && t.Amount == p.Amount && t.Date == invoice.Date
                        && party == invoice.PartyId && roles[account] == p.Account;
                }));
                if (!matches) return $"The entries of document {invoice.Number} don't match it.";
            }

            return null;
        }
    }
}
