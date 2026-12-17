# Prisma RGB

Sincroniza as luzes RGB do PC (teclado, mouse, placa-mãe, fitas, fans com controlador compatível…) num efeito só, com uma interface bonita e quase nenhum consumo.

- **9 efeitos sincronizados:** onda arco-íris, espectro, cor fixa, respiração, degradê, estrelas, ondas, música (reage ao som do PC) e tela (segue as cores do monitor).
- **Leve:** com a janela fechada, a interface é descarregada da memória e o app roda em prioridade baixa, sem disputar CPU com jogos.
- **Fotos dos aparelhos:** baixadas de um catálogo online ([`catalog/photos.json`](catalog/photos.json)) ou do Wikimedia Commons; dá para escolher uma foto sua.
- **Atualização automática** pelas versões publicadas aqui no GitHub, com verificação SHA-256.

## Instalar

1. Baixe `PrismaRGB-Setup.zip` na página de [versões](../../releases/latest) e extraia.
2. Dê dois cliques em `Instalar.cmd`.

Precisa do .NET 9 Desktop Runtime (o Windows avisa e oferece o download se faltar) e do WebView2 (já vem no Windows 11).

## Como funciona

O controle do hardware é feito pelo [OpenRGB](https://openrgb.org) (GPL-2.0), que vai junto no instalador e roda escondido como servidor local. O Prisma RGB conversa com ele pelo protocolo do OpenRGB SDK, calcula os efeitos e manda as cores para todos os aparelhos ao mesmo tempo. O código-fonte do OpenRGB está em <https://codeberg.org/OpenRGB/OpenRGB>.

## Adicionar fotos ao catálogo

Edite `catalog/photos.json`: cada item tem `match` (trechos que precisam aparecer no nome do aparelho; alternativas separadas por `|`) e `images` (links de imagens PNG ou JPG, de preferência com fundo transparente ou branco).

## Compilar

```powershell
.\build-release.ps1 -OpenRgbDir "C:\caminho\para\OpenRGB Windows 64-bit"
```

Gera em `dist/` o `PrismaRGB-Setup.zip` (instalação completa) e o `PrismaRGB-update.zip` + `.sha256` (usados pelo atualizador).
