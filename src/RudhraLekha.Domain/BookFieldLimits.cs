namespace RudhraLekha.Domain;

/// <summary>Storage limits for the same fields in PostgreSQL, device books and the shared forms.</summary>
public static class BookFieldLimits
{
    public const int Name = 200;
    public const int Phone = 32;
    public const int Email = 200;
    public const int Address = 300;
    public const int Pan = 20;
    public const int Currency = 3;
    public const int TimeZoneId = 64;
    public const int PartyCategoryName = 100;
    public const int CategoryName = 100;
    public const int AccountNumber = 50;
    public const int VoucherNo = 40;
    public const int Remarks = 500;
    public const int ChequeNo = 40;
    public const int AttachmentName = 260;
    public const int ProductUnit = 20;
    public const int LineDescription = 300;
    public const int SupplierBillNo = 40;
}
