<div align="center">

[Español](README.md) | [English](README.en.md) | **Português**

<img src="docs/media/banner.png" alt="PowerBay" width="720">

**Um player de música para Windows com motor de áudio próprio: equalizador de 3 a 20 bandas, saída hi-res, visualizador MilkDrop e a sua biblioteca local em primeiro lugar. Spotify, TIDAL e YouTube Music tocam direto pelo mesmo motor.**

<img src="docs/media/showcase.gif" alt="Demonstração: você busca uma música, acompanha a letra sincronizada, abre o visualizador e ajusta o equalizador" width="720">

[![Última versão](https://img.shields.io/github/v/release/matiasdante/powerbay?style=flat-square&color=7c4dff&label=vers%C3%A3o)](https://github.com/matiasdante/powerbay/releases/latest)
![Windows 10+ x64](https://img.shields.io/badge/Windows-10%2B%20x64-7c4dff?style=flat-square)
![.NET 10](https://img.shields.io/badge/.NET-10-512bd4?style=flat-square)
![C++20](https://img.shields.io/badge/core-C%2B%2B20-00599c?style=flat-square)
![Rust](https://img.shields.io/badge/sidecars-Rust-b7410e?style=flat-square)
![Licença MIT](https://img.shields.io/badge/licen%C3%A7a-MIT-3da639?style=flat-square)

[Início rápido](#início-rápido) | [Showcase](#showcase) | [Como funciona](#como-funciona) | [Música online](#música-online) | [Configuração](#configuração) | [Perguntas frequentes](#perguntas-frequentes) | [Desenvolvimento](#desenvolvimento)

</div>

## Início rápido

Você precisa do Windows 10 (1809) ou posterior de 64 bits e de conexão com a internet durante a instalação.

1. Baixe `PowerBay-<versão>-x64-setup.exe` em [Releases](https://github.com/matiasdante/powerbay/releases) e execute. O instalador baixa o que falta (bibliotecas de áudio, runtimes do .NET 10 e do C++, os sidecars do Spotify, TIDAL e YouTube Music, e o `yt-dlp`), confere cada arquivo com o seu SHA-256 e não pede administrador.
2. Toque em **Menu → Adicionar pasta de música** e escolha a sua pasta. A varredura roda em segundo plano.
3. Dê dois cliques em uma música em **Músicas**. Na aba **Som** você ajusta o equalizador enquanto toca.
4. Opcional: em **Menu → Contas** conecte Spotify, TIDAL ou YouTube Music para buscar e ouvir os catálogos deles.

O instalador é assinado com um certificado gratuito da SignPath Foundation ([política de assinatura](#code-signing-policy)). O SmartScreen ainda pode avisar enquanto o instalador acumula reputação: clique em **Mais informações → Executar assim mesmo**. Sem internet ou sem contas, a biblioteca local funciona do mesmo jeito.

## Showcase

<table>
  <tr>
    <td width="50%"><img src="docs/media/player.png" alt="Player com capa, forma de onda como barra de busca e a qualidade real do stream"><br><sub><b>Player.</b> Capa, forma de onda como barra de busca e a qualidade real do stream: formato, bits, kHz, EQ e WASAPI.</sub></td>
    <td width="50%"><img src="docs/media/eq.png" alt="Aba Som com o equalizador ativo: preamp e dez bandas com faders"><br><sub><b>Som.</b> Equalizador de 3 a 20 bandas com preamp, e abas para knobs (balanço, expansão estéreo, tempo) e reverb.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/media/presets.png" alt="Seletor de presets com os incluídos e o catálogo do AutoEq"><br><sub><b>Presets.</b> Os incluídos, os seus e mais de 10 000 fones do AutoEq, com a curva de cada um.</sub></td>
    <td width="50%"><img src="docs/media/visualizer.webp" alt="Visualizador projectM com um preset MilkDrop violeta"><br><sub><b>Visualizador.</b> projectM com presets MilkDrop que mudam sozinhos, ou o espectro desenhado à mão.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/media/menu.png" alt="Menu com contas, letras e marcadores, visualizador e aparência"><br><sub><b>Menu.</b> Contas, letras e marcadores, visualizador e aparência.</sub></td>
    <td width="50%"><img src="docs/media/accounts.png" alt="Contas do Spotify, TIDAL e YouTube Music sem conectar"><br><sub><b>Contas.</b> Spotify, TIDAL e YouTube Music, cada um com um botão <i>Conectar</i>; a engrenagem abre as opções avançadas.</sub></td>
  </tr>
</table>

> As capturas mostram o app em espanhol; você muda para português em **Menu → Aparência → Idioma**.

- **Biblioteca local.** MP3, FLAC, OGG, Opus, M4A, WAV, WavPack e APE. Tags com TagLib, capas em cache, favoritos, acesso rápido ao que você ouviu por último, fila editável e editor de tags.
- **Som.** Equalizador gráfico que vai de 3 a 20 bandas, com preamp, tom, espaço e reverb, limitador, ReplayGain, crossfade, gapless e mudança de tempo sem alterar o tom. Você importa curvas `.txt` do AutoEq ou escolhe uma do catálogo.
- **Saída hi-res.** WASAPI compartilhado ou exclusivo, reamostragem com soxr e dither só quando o sinal foi processado. Sem processar, a saída é idêntica ao arquivo.
- **Visualizador.** projectM com presets MilkDrop, ou o espectro desenhado à mão.
- **Letras e marcadores.** Letras LRC sincronizadas, do arquivo, do serviço ou do LRCLIB, e marcadores dentro da faixa.
- **Música online.** Spotify, TIDAL e YouTube Music com busca, a sua biblioteca pessoal e streaming direto (FLAC hi-res no TIDAL, até 320 kbps no Spotify Premium, Opus ou AAC no YouTube Music). Tudo passa pelo mesmo motor e pelo mesmo equalizador.
- **Listas universais.** Listas que misturam, na mesma ordem, faixas locais e do Spotify, TIDAL e YouTube Music, e criação de listas na sua conta de cada serviço.
- **Três idiomas.** Español, English e Português, em **Menu → Aparência → Idioma** (aplica ao reiniciar).
- **Windows de verdade.** Teclas de mídia, SMTC, bandeja e temas Escuro, AMOLED e Claro com cores de destaque.

## Como funciona

O PowerBay são três peças que conversam por fronteiras simples:

1. **O core** (`powerbaycore.dll`, C++20) decodifica com FFmpeg, aplica a cadeia de áudio e entrega ao WASAPI. A ordem é fixa: preamp → equalizador → tom → espaço → reverb → limitador. A thread de áudio nunca chama o .NET.
2. **O app** (.NET 10 + Avalonia) decide *o que* toca e *quando*: biblioteca em SQLite, fila, listas, repetir e embaralhar. O core decide *como* soa. Eles conversam por uma fronteira em C.
3. **Os sidecars** (`pb-spotify`, `pb-tidal` e `pb-youtube`, em Rust) são um processo por serviço: fazem login, buscam, resolvem a faixa e servem o áudio por uma URL local.

```
PowerBay (.NET 10 / Avalonia)
  ├─ pb-spotify.exe  ──► Ogg Vorbis ──┐
  ├─ pb-tidal.exe    ──► FLAC / AAC ──┼─► core C++ (FFmpeg → DSP → WASAPI)
  ├─ pb-youtube.exe  ──► Opus / AAC ──┤
  └─ yt-dlp.exe (reserva) ──► Opus ───┘
```

Mais design e decisões: [docs/architecture.md](docs/architecture.md). O contrato dos sidecars está em [docs/sidecars.md](docs/sidecars.md).

## Música online

| Serviço | Login | Áudio | Letras |
| --- | --- | --- | --- |
| **Spotify** | Botão **Conectar**, sem portal de desenvolvedor | Ogg Vorbis, até 320 kbps com Premium | Sincronizadas do Spotify, depois LRCLIB |
| **TIDAL** | Código no navegador (Device Code), sem Client ID | FLAC Hi-Res ou Lossless, e AAC conforme a faixa | Do TIDAL, depois LRCLIB |
| **YouTube Music** | Conta do Google em uma janela integrada, ou `cookies.txt` em `⚙` | Opus 48 kHz ou AAC | Do YouTube Music, depois LRCLIB |

O caminho de uma faixa online:

1. Em **Buscar** você escolhe a fonte (**Todos**, **Local**, **Spotify**, **TIDAL** ou **YouTube**) e digita. Com uma conta conectada, busca no catálogo dela; sem contas, cai para o YouTube com o `yt-dlp`.
2. O sidecar do serviço resolve a faixa e serve o áudio em `127.0.0.1`. O core abre como mais uma faixa: tem equalizador, ReplayGain e gapless.
3. Se o sidecar falha (conta Spotify Free, serviço fora do ar, mais de 10 s de espera), o PowerBay o marca como degradado por 5 minutos, avisa na tela e procura o melhor equivalente no YouTube com o `yt-dlp`.

**São integrações não oficiais.** O PowerBay as usa a partir do seu computador e com as suas contas, mas um serviço pode mudar o protocolo e quebrá-las. Quando isso acontece, o app não fecha: continua com a sua música local e com o `yt-dlp`. Detalhes em [docs/integrations.md](docs/integrations.md).

## Configuração

Tudo é opcional. Os dados ficam em `%LOCALAPPDATA%\PowerBay` (banco `library.db`, cache de capas e certificados).

| Variável ou ajuste | Para que serve |
| --- | --- |
| `POWERBAY_DATA` | Pasta de dados no lugar de `%LOCALAPPDATA%\PowerBay`. Serve para ter perfis separados. |
| `POWERBAY_VOLUME` | Volume inicial, de `0` a `1`. Útil para testar sem sustos. |
| `POWERBAY_NO_RESTORE` | Com valor `1`, não restaura a fila nem a posição da sessão anterior. |
| `POWERBAY_NO_UPDATE_CHECK` | Com valor `1`, não consulta ao iniciar se há uma versão nova. |
| `tools\yt-dlp.exe` | O app procura o `yt-dlp` em `tools\` junto ao executável, depois na mesma pasta e por último no `PATH`. |
| Ajuste `ytdlp.path` | Caminho próprio para o `yt-dlp.exe`, guardado na tabela `settings` do `library.db`. Tem prioridade sobre os demais. |

### Contas

Tudo é feito em **Menu → Contas**. Cada serviço tem um botão **Conectar** e uma engrenagem `⚙` com as opções avançadas.

- **Spotify.** Toque em **Conectar** e siga o login. Com a sessão iniciada, a aba **Spotify** de **Biblioteca** mostra as suas listas e favoritas. O áudio direto precisa do **Spotify Premium**: com uma conta Free, a faixa é resolvida com o `yt-dlp`.
- **TIDAL.** Toque em **Conectar**: o app mostra um código e abre `link.tidal.com` no navegador. Não é preciso criar um app nem colar um Client ID.
- **YouTube Music.** Toque em **Conectar** e faça login com o Google na janela integrada (usa WebView2). Se preferir, carregue um `cookies.txt` em `⚙`.

As sessões e os tokens são guardados criptografados com DPAPI, atrelados ao seu usuário do Windows. Para sair de uma conta, volte a **Menu → Contas** e toque em **Sair**.

## Perguntas frequentes

**A música do Spotify, TIDAL e YouTube Music toca direto?** Sim. Cada serviço tem um sidecar em Rust que faz login com a sua conta e entrega o áudio ao motor do PowerBay, então passa pelo mesmo equalizador da sua música local. Com Spotify Free, ou se um serviço falha, a faixa é resolvida com o `yt-dlp`.

**Preciso criar um app de desenvolvedor?** Não. O TIDAL conecta com um código no navegador, o YouTube Music com a sua conta do Google e o Spotify com o botão **Conectar**.

**São integrações oficiais?** Não. Podem parar de funcionar se um serviço mudar o protocolo. Nesse caso o PowerBay continua com a sua música local e com o `yt-dlp`, e avisa na tela.

**Onde ficam os meus dados?** Em `%LOCALAPPDATA%\PowerBay` (ou em `POWERBAY_DATA`). A biblioteca e os ajustes estão em `library.db`. Para começar do zero, feche o app e apague essa pasta.

**Por que uma faixa online diz que falta o `yt-dlp`?** Porque ele não foi encontrado. O instalador o deixa em `tools\` junto ao `PowerBay.exe`; se sumiu, copie o `yt-dlp.exe` para lá ou coloque no `PATH`. O app não o baixa sozinho. Sem ele, a biblioteca local e os serviços com conta funcionam igual, mas não há reserva nem busca sem conta.

**E o áudio de alta resolução?** No modo exclusivo, o PowerBay testa taxa e formato com o dispositivo e só aceita os que ele recebe sem conversão. Se não conseguir, volta ao compartilhado e avisa. O selo sob a forma de onda mostra a qualidade real do stream.

**Existe versão para macOS ou Linux?** Não. O core usa WASAPI e o app mira o Windows. A UI é Avalonia, então a troca de plataforma está no core, não na interface.

**É um clone do Poweramp?** Este é um projeto acadêmico inspirado no comportamento do player Android. Nenhum código, marca ou texto desse app foi portado. Os ícones e a identidade visual do PowerBay são próprios.

**Que licenças têm as dependências?** FFmpeg, soxr, projectM e TagLibSharp são LGPL e vinculadas dinamicamente. O resto é MIT, Apache ou similar. A tabela completa está em [docs/THIRD_PARTY.md](docs/THIRD_PARTY.md).

## Code signing policy

Free code signing provided by [SignPath.io](https://signpath.io), certificate by [SignPath Foundation](https://signpath.org).

O instalador (`PowerBay-<versão>-x64-setup.exe`) e os binários próprios (`PowerBay.exe`, `powerbaycore.dll` e os sidecars `pb-*.exe`) são assinados no pipeline do GitHub Actions deste repositório ([release.yml](.github/workflows/release.yml)), somente ao publicar uma tag `v*` compilada a partir do código público. As bibliotecas de terceiros não são assinadas com este certificado.

- **Autor, revisor e aprovador:** [matiasdante](https://github.com/matiasdante).
- **Privacidade:** veja a [política de privacidade](docs/PRIVACY.md).

## Desenvolvimento

Requisitos: Visual Studio com C++ (MSVC, CMake e Ninja), vcpkg em `_work\vcpkg`, o SDK do .NET 10 e, para os sidecars, a toolchain do Rust.

```powershell
# core (x64 ou x86); em x64 também roda o ctest
tools\build-core.cmd x64

# app e testes do .NET
dotnet build src\PowerBay.App -c Release -p:Platform=x64
dotnet test PowerBay.slnx

# sidecars (um por serviço)
cargo build --release --manifest-path sidecars\pb-youtube\Cargo.toml
```

Estrutura:

- `core/`: motor de áudio em C++20 com API em C.
- `src/`: `Core.Interop` (P/Invoke), `PowerBay.Library` (SQLite, varredura, tags), `PowerBay.Playback` (fila e controle), `PowerBay.Streaming` (resolução de streams, sidecars, yt-dlp) e `PowerBay.App` (Avalonia).
- `sidecars/`: `pb-spotify`, `pb-tidal` e `pb-youtube`, três crates Rust independentes.
- `installer/`: script do Inno Setup.
- `tests/`: testes do .NET e do core.
- `tools/`: scripts de build e `pb-inspect`, uma CLI de auditoria visual e de acessibilidade.
- `data/`: presets de equalização e do visualizador.
- `docs/`: arquitetura, integrações, sidecars e licenças.

Quer ajudar? Leia o [CONTRIBUTING.md](CONTRIBUTING.md); as mudanças de cada versão estão no [CHANGELOG.md](CHANGELOG.md).
