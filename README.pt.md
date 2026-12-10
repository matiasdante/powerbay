<div align="center">

[Español](README.md) | [English](README.en.md) | **Português**

<img src="docs/media/banner.png" alt="PowerBay" width="720">

**Um player de música para Windows com motor de áudio próprio: equalizador de 10 bandas, saída hi-res, visualizador MilkDrop e a sua biblioteca local em primeiro lugar. Spotify e TIDAL fornecem os metadados.**

<img src="docs/media/showcase.gif" alt="Demonstração: você toca um FLAC, ajusta o equalizador e abre o visualizador" width="896">

![Windows x64 e x86](https://img.shields.io/badge/Windows-x64%20%7C%20x86-7c4dff?style=flat-square)
![.NET 10](https://img.shields.io/badge/.NET-10-512bd4?style=flat-square)
![C++20](https://img.shields.io/badge/core-C%2B%2B20-00599c?style=flat-square)

[Início rápido](#início-rápido) | [Showcase](#showcase) | [Como funciona](#como-funciona) | [Configuração](#configuração) | [Perguntas frequentes](#perguntas-frequentes) | [Desenvolvimento](#desenvolvimento)

</div>

## Início rápido

Você precisa do Windows 10 (1809) ou posterior de 64 bits e de conexão com a internet durante a instalação.

1. Baixe `PowerBay-<versão>-x64-setup.exe` em [Releases](https://github.com/matiasdante/powerbay/releases) e execute. O instalador baixa o que falta (bibliotecas de áudio, runtimes do .NET 10 e do C++, e o `yt-dlp`) e não pede administrador.
2. Toque em **Menu → Adicionar pasta de música** e escolha a sua pasta. A varredura roda em segundo plano.
3. Clique duas vezes em uma música em **Músicas**. Na aba **Som** você ajusta o equalizador enquanto toca.

A música online usa o `yt-dlp`, que o instalador deixa em `tools\` (veja [Configuração](#configuração)). Sem ele, a biblioteca local funciona igual e uma faixa online falha sozinha, sem fechar o app.

## Showcase

<table>
  <tr>
    <td width="50%"><img src="docs/media/player.png" alt="Player com capa, forma de onda como barra de busca e a qualidade real do arquivo"><br><sub><b>Player.</b> Capa, forma de onda como barra de busca e a qualidade real do arquivo.</sub></td>
    <td width="50%"><img src="docs/media/eq.png" alt="Aba Som: preamp e dez bandas com faders"><br><sub><b>Som.</b> Preamp, dez bandas, tom, limitador, reverb e presets do AutoEq.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/media/menu.png" alt="Menu com letras, visualizador, aparência, Spotify, TIDAL e contas"><br><sub><b>Menu.</b> Letras, visualizador, aparência e as suas contas online.</sub></td>
    <td width="50%"><img src="docs/media/accounts.png" alt="Menu Contas com os campos do Spotify e do TIDAL vazios"><br><sub><b>Contas.</b> Você cola as suas credenciais, o app as valida e depois ficam «Ver minhas playlists» e «Sair».</sub></td>
  </tr>
</table>

- **Biblioteca local.** MP3, FLAC, OGG, Opus, M4A, WAV, WavPack e APE. Tags com TagLib, capas em cache, playlists, fila editável e editor de tags.
- **Som.** Equalizador paramétrico com preamp, tom, espaço e reverb, limitador, ReplayGain, crossfade, gapless e mudança de tempo sem alterar o tom. Você importa curvas `.txt` do AutoEq ou escolhe uma do catálogo.
- **Saída hi-res.** WASAPI compartilhado ou exclusivo, reamostragem com soxr e dither só quando o sinal foi processado. Sem processar, a saída é idêntica ao arquivo.
- **Visualizador.** projectM com presets MilkDrop, ou o espectro desenhado à mão.
- **Letras e marcadores.** Letras LRC sincronizadas e marcadores dentro da faixa.
- **Online.** Busca e playlists do Spotify e do TIDAL com metadados oficiais. O áudio é resolvido à parte e passa pelo mesmo motor e pelo mesmo equalizador.
- **Três idiomas.** Español, English e Português, em **Menu → Aparência → Idioma** (aplicado ao reiniciar).
- **Windows de verdade.** Teclas de mídia, SMTC, bandeja e temas Escuro, AMOLED e Claro com cores de destaque.

## Como funciona

O PowerBay são duas metades que conversam por uma fronteira em C:

1. **O core** (`powerbaycore.dll`, C++20) decodifica com FFmpeg, aplica a cadeia de áudio e a entrega ao WASAPI. A ordem é fixa: preamp → equalizador → tom → espaço → reverb → limitador. A thread de áudio nunca chama o .NET.
2. **O app** (.NET 10 + Avalonia) decide *o que* toca e *quando*: biblioteca em SQLite, fila, playlists, repetir e embaralhar. O core decide *como* soa.

As faixas online seguem este caminho:

1. Em **Músicas**, digite na busca e toque em **Online**. Com uma conta conectada, busca com os metadados oficiais (título, artista, álbum, duração, ISRC). Sem contas, busca direto no YouTube.
2. Um comparador escolhe a melhor correspondência por ISRC, artista, título e duração.
3. O `yt-dlp` resolve a URL do áudio e o core a abre por HTTPS (OpenSSL com os certificados raiz do Windows). A partir daí é mais uma faixa: tem equalizador, ReplayGain e gapless.

**O que cada serviço faz.** Spotify e TIDAL entregam apenas metadados e playlists, nunca áudio. A documentação do TIDAL só permite reproduzir com o seu Player SDK, que não existe para este motor, então o PowerBay não tenta isso nem usa endpoints privados. Detalhes em [docs/integrations.md](docs/integrations.md).

Mais design e decisões: [docs/architecture.md](docs/architecture.md).

## Configuração

Tudo é opcional. Os dados ficam em `%LOCALAPPDATA%\PowerBay` (banco `library.db`, cache de capas e certificados).

| Variável ou ajuste | Para que serve |
| --- | --- |
| `POWERBAY_DATA` | Pasta de dados no lugar de `%LOCALAPPDATA%\PowerBay`. Serve para ter perfis separados. |
| `POWERBAY_VOLUME` | Volume inicial, de `0` a `1`. Útil para testar sem sustos. |
| `POWERBAY_NO_RESTORE` | Com o valor `1`, não restaura a fila nem a posição da sessão anterior. |
| `POWERBAY_NO_UPDATE_CHECK` | Com o valor `1`, não verifica se há uma nova versão ao iniciar. |
| `tools\yt-dlp.exe` | O app procura o `yt-dlp` em `tools\` ao lado do executável, depois na mesma pasta e por último no `PATH`. |
| Ajuste `ytdlp.path` | Caminho próprio para o `yt-dlp.exe`, guardado na tabela `settings` do `library.db`. Tem prioridade sobre os demais. |

### Spotify

1. Em [developer.spotify.com](https://developer.spotify.com/dashboard) crie um app e adicione este Redirect URI: `http://127.0.0.1:53682/callback`.
2. Em **Menu → Contas**, cole o Client ID e o Client Secret e toque em **Conectar**. O app valida as credenciais antes de ocultar os campos. Com a sessão iniciada, o botão **Biblioteca do Spotify**, ao lado do título **Biblioteca**, abre suas playlists.
3. No modo de desenvolvimento, o Spotify exige Premium do dono do app e admite até cinco usuários. A busca devolve no máximo 10 resultados por pedido.

### TIDAL

1. Em [developer.tidal.com](https://developer.tidal.com) crie um app e registre o Redirect URI `http://127.0.0.1:53683/callback`.
2. Em **Menu → Contas**, cole o Client ID. Não leva secret: o login usa PKCE e é feito no navegador. Com a sessão iniciada, o botão **Biblioteca do TIDAL**, ao lado do título **Biblioteca**, abre suas playlists.
3. Scopes que pede: `user.read collection.read playlists.read search.read`. As faixas do TIDAL ainda não trazem capa.

O client secret e os tokens de sessão são guardados cifrados com DPAPI, atrelados ao seu usuário do Windows. O Client ID é guardado em texto claro.

## Perguntas frequentes

**Toca música do Spotify ou do TIDAL diretamente?** Não. Ambos fornecem metadados e playlists. O áudio vem do `yt-dlp` e passa pelo motor do PowerBay. O TIDAL só permite reproduzir com o seu Player SDK e o PowerBay não usa vias não oficiais.

**Onde ficam os meus dados?** Em `%LOCALAPPDATA%\PowerBay` (ou em `POWERBAY_DATA`). A biblioteca e os ajustes estão no `library.db`. Para recomeçar do zero, feche o app e apague essa pasta.

**Por que uma faixa online diz que falta o `yt-dlp`?** Porque não o encontra. Copie o `yt-dlp.exe` para `tools\` ao lado do `PowerBay.exe` ou coloque-o no `PATH`. O app não o baixa sozinho.

**E o áudio de alta resolução?** No modo exclusivo, o PowerBay testa taxa e formato com o dispositivo e só aceita os que ele recebe sem conversão. Se não conseguir, volta ao compartilhado e avisa. A barra sob a capa mostra a qualidade real do arquivo.

**Há versão para macOS ou Linux?** Não. O core usa WASAPI e o app mira o Windows. A UI é Avalonia, então a mudança de plataforma está no core, não na interface.

**É um clone do Poweramp?** Este é um projeto acadêmico inspirado no comportamento do player Android. Nenhum código, marca ou texto desse app foi portado. Os ícones e a identidade visual do PowerBay são próprios.

**Que licenças têm as dependências?** FFmpeg, soxr, projectM e TagLibSharp são LGPL e estão ligadas dinamicamente. O restante é MIT, Apache ou similar. A tabela completa está em [docs/THIRD_PARTY.md](docs/THIRD_PARTY.md).

## Desenvolvimento

Requisitos: Visual Studio com C++ (MSVC, CMake e Ninja), vcpkg em `_work\vcpkg` e o SDK do .NET 10.

```powershell
# core (x64 ou x86); no x64 também roda o ctest
tools\build-core.cmd x64

# app e testes do .NET
dotnet build src\PowerBay.App -c Release -p:Platform=x64
dotnet test PowerBay.slnx
```

Estrutura:

- `core/`: motor de áudio em C++20 com API em C.
- `src/`: `Core.Interop` (P/Invoke), `PowerBay.Library` (SQLite, varredura, tags), `PowerBay.Playback` (fila e controle), `PowerBay.Streaming` (Spotify, TIDAL, yt-dlp) e `PowerBay.App` (Avalonia).
- `tests/`: testes do .NET e do core.
- `data/`: presets de equalização e do visualizador.
- `docs/`: arquitetura e integrações.

Quer ajudar? Leia o [CONTRIBUTING.md](CONTRIBUTING.md) (em espanhol); as mudanças de cada versão estão no [CHANGELOG.md](CHANGELOG.md).
