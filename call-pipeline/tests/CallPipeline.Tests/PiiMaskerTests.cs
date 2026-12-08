using CallPipeline.Core.Masking;

namespace CallPipeline.Tests;

public sealed class PiiMaskerTests
{
    [Theory]
    [InlineData("Adresim kerem@example.com. Teşekkürler.", "Adresim [EMAIL]. Teşekkürler.")]
    [InlineData("Numaram 0532 123 45 67, arayın.", "Numaram [PHONE], arayın.")]
    [InlineData("Numaram +90 532 123 4567.", "Numaram [PHONE].")]
    [InlineData("TC kimlik numaram 10000000146.", "TC kimlik numaram [ID_NUMBER].")]
    [InlineData("Kartım 4111 1111 1111 1111.", "Kartım [CARD].")]
    [InlineData("IBAN TR33 0006 1005 1978 6457 8413 26 olsun.", "IBAN [IBAN] olsun.")]
    [InlineData("Kerem Bey, yarın arayalım.", "[NAME] Bey, yarın arayalım.")]
    [InlineData("Sayın Ata Bey geldi.", "Sayın [NAME] Bey geldi.")]
    [InlineData("Ben Ece. Size nasıl yardımcı olabilirim?", "Ben [NAME]. Size nasıl yardımcı olabilirim?")]
    [InlineData("Mert Can Yılmaz olarak kaydettim.", "[NAME] olarak kaydettim.")]
    [InlineData("Bunu Kerem'e iletirim.", "Bunu [NAME]'e iletirim.")]
    public void Masks_personal_data(string input, string expected) =>
        Assert.Equal(expected, PiiMasker.Mask(input).Text);

    [Theory]
    [InlineData("Fatura numarası 10000000147.")]           // fails the ID number checksum
    [InlineData("Sipariş 4111 1111 1111 1112.")]           // fails Luhn
    [InlineData("TR33 0006 1005 1978 6457 8413 27")]       // fails mod 97
    [InlineData("Pazartesi saat 12.00'de, Yıldız Yazılım adına.")]
    public void Leaves_text_that_is_not_personal_data(string input) =>
        Assert.Equal(input, PiiMasker.Mask(input).Text);

    [Fact]
    public void Counts_what_was_masked_without_keeping_the_values()
    {
        var result = PiiMasker.Mask("Kerem Bey, e-postanız kerem@example.com, numaranız 0532 123 45 67.");

        Assert.Equal(["EMAIL:1", "NAME:1", "PHONE:1"], result.Counts.Select(kv => $"{kv.Key}:{kv.Value}").Order());
    }
}
