using RudhraLekha.Domain;

namespace RudhraLekha.Domain.Tests;

public sealed class PhoneNumbersTests
{
    [Theory]
    [InlineData("9841234567", "9841234567")]
    [InlineData(" 984-123 4567 ", "9841234567")]
    [InlineData("+977 9841234567", "9841234567")]
    [InlineData("+977-984-123-4567", "9841234567")]
    [InlineData("009779841234567", "9841234567")]
    [InlineData("(984) 123.4567", "9841234567")]
    [InlineData("९८४१२३४५६७", "9841234567")]
    [InlineData("+14155550123", "14155550123")] // other countries keep their full number
    public void Different_ways_of_writing_a_number_give_one_form(string input, string expected) =>
        Assert.Equal(expected, PhoneNumbers.Normalize(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("user@example.com")]
    [InlineData("98412A4567")]
    [InlineData("123456")] // too short
    [InlineData("1234567890123456")] // too long
    [InlineData("984+1234567")] // plus only at the start
    public void Text_that_is_not_a_phone_number_gives_null(string? input) =>
        Assert.Null(PhoneNumbers.Normalize(input));

    [Theory]
    [InlineData("a@b.test", true)]
    [InlineData("9841234567", false)]
    [InlineData(null, false)]
    public void An_at_sign_means_email(string? input, bool expected) =>
        Assert.Equal(expected, PhoneNumbers.LooksLikeEmail(input));
}
