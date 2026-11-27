using System.Net;
using System.Windows;
using SistecHub.Core;
using SistecHub.Modulos.GLPI.Chamados;
using Xunit;

namespace SistecHub.Tests;

[Collection("InputBlockerSequential")]
public sealed class AberturaChamadoTests
{
    [Fact]
    public async Task AberturaChamadoWpfControl_StartsWithEmptyRemoteFieldsAndMatchingFormatting()
    {
        var dispatcher = WpfTestThread.EnsureDispatcher();
        await dispatcher.InvokeAsync(() =>
        {
            var ctrl = new AberturaChamadoWpfControl();

            Assert.Equal("", ctrl.RemotoId);
            Assert.Equal("", ctrl.AnyDesk);
            Assert.False(ctrl.SalvarContato);
            Assert.Equal(ctrl.TxtAnyDesk.FontWeight, ctrl.TxtRemotoId.FontWeight);
            Assert.Equal(ctrl.TxtAnyDesk.Foreground, ctrl.TxtRemotoId.Foreground);
            Assert.Equal(ctrl.HintAnyDesk.Text, ctrl.HintRemotoId.Text);

            ctrl.RemotoId = "840 480-854abc";
            ctrl.AnyDesk = "123 456-789xyz";

            Assert.Equal("840480854", ctrl.RemotoId);
            Assert.Equal("123456789", ctrl.AnyDesk);
        });
    }

    [Fact]
    public void ChamadoParaGlpi_MontarDescricao_DoesNotFallbackToSettingsRemotoId_WhenOnlyAnyDeskProvided()
    {
        var settings = new AppUserSettings
        {
            RemotoId = "840480854"
        };

        var htmlOnlyAnyDesk = WebUtility.HtmlDecode(ChamadoParaGLPI.MontarDescricao(
            textoProblema: "Impressora offline",
            whatsapp: "11999999999",
            nomeContato: "Maria",
            anyDesk: "987654321",
            anyDeskNaoSeAplica: false,
            remotoId: "",
            observacoes: "",
            settings: settings));

        Assert.Contains("AnyDesk: 987654321", htmlOnlyAnyDesk);
        Assert.DoesNotContain("Acesso Remoto SistecHUB", htmlOnlyAnyDesk);

        var htmlOnlySistec = WebUtility.HtmlDecode(ChamadoParaGLPI.MontarDescricao(
            textoProblema: "Impressora offline",
            whatsapp: "11999999999",
            nomeContato: "Maria",
            anyDesk: "",
            anyDeskNaoSeAplica: false,
            remotoId: "840480854",
            observacoes: "",
            settings: settings));

        Assert.Contains("Acesso Remoto SistecHUB: 840 480 854", htmlOnlySistec);
        Assert.DoesNotContain("AnyDesk", htmlOnlySistec);

        var htmlNaoSeAplica = WebUtility.HtmlDecode(ChamadoParaGLPI.MontarDescricao(
            textoProblema: "Impressora offline",
            whatsapp: "11999999999",
            nomeContato: "Maria",
            anyDesk: "",
            anyDeskNaoSeAplica: true,
            remotoId: "",
            observacoes: "",
            settings: settings));

        Assert.DoesNotContain("AnyDesk", htmlNaoSeAplica);
        Assert.DoesNotContain("não se aplica", htmlNaoSeAplica);
        Assert.DoesNotContain("Acesso Remoto SistecHUB", htmlNaoSeAplica);
    }
}
