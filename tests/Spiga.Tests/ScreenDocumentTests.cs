using System.Text;
using Spiga.UI.Services;
using Xunit;

namespace Spiga.Tests;

// The document of the screens: what a file is, by its content first.
public class ScreenDocumentTests
{
    [Fact]
    public void A_pdf_is_known_by_its_header_whatever_its_name()
    {
        Assert.Equal(DocumentKind.Pdf, ScreenDocumentService.KindOf("%PDF-1.7\n..."u8.ToArray(), "consignes.txt"));
    }

    [Fact]
    public void A_text_file_is_a_txt_without_binary_content()
    {
        Assert.Equal(DocumentKind.Text, ScreenDocumentService.KindOf(Encoding.UTF8.GetBytes("Port des gants obligatoire."), "consigne.TXT"));
        Assert.Null(ScreenDocumentService.KindOf(new byte[] { 0x41, 0x00, 0x42 }, "binaire.txt"));
        Assert.Null(ScreenDocumentService.KindOf(Encoding.UTF8.GetBytes("<html></html>"), "page.html"));
    }

    [Fact]
    public void Text_saved_by_old_notepad_still_reads_its_accents()
    {
        Assert.Equal("Équipe été", ScreenDocumentService.ReadText(Encoding.Latin1.GetBytes("Équipe été")));
        Assert.Equal("Équipe été", ScreenDocumentService.ReadText(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("Équipe été")).ToArray()));
    }
}
