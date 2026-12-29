# Nilpédia RetroGames — App UWP para Xbox Series S|X (Dev Mode)

Aplicativo UWP nativo em **WinUI 2.8 + WebView2 (Chromium)** que carrega o **Nilpédia** online (`https://nilpedia-retrogames.web.app/`) e permite **escolher livremente a pasta no pendrive ou SSD USB** em cada download.

## Como compilar na nuvem (GitHub Actions — 100% gratuito)
1. Crie um repositório no GitHub (público ou privado).
2. Envie todos os arquivos deste ZIP para a raiz do repositório (mantendo a pasta `.github/workflows/build-xbox-msix.yml`).
3. No GitHub, abra a aba **Actions** > clique em **Build Nilpédia Xbox UWP (.msix)** > **Run workflow**.
4. Aguarde a compilação terminar (alguns minutos) e baixe o arquivo **Nilpedia-Xbox-DevMode-x64** em **Artifacts**.

## Como instalar no Xbox Series S|X (Dev Mode)
1. Extraia o arquivo baixado do GitHub Actions no PC.
2. Abra o **Xbox Device Portal** no navegador (`https://<IP-DO-XBOX>:11443`).
3. Em **My games & apps**, clique em **Add**:
   - Selecione o arquivo `.msix` / `.appx` principal.
   - Em **Dependencies**, adicione os arquivos `.appx` da subpasta `Dependencies\x64\` (`Microsoft.UI.Xaml.2.8` e `Microsoft.VCLibs.x64.14.00`).
4. Clique em **Start** e aguarde a instalação concluir.
5. **IMPORTANTE:** no Dev Home do Xbox, mantenha o **App type** como **`App`** (NÃO mude para `Game`, pois apps WebView2 funcionam de forma mais estável em modo App).

## Requisito do Pendrive / SSD USB
- Unidade formatada em **NTFS** com permissão de controle total para **ALL APPLICATION PACKAGES (`*S-1-15-2-1`)**.
- Em todo download iniciado no app, o seletor de pastas será aberto para você navegar pelo SSD, escolher a pasta exata do console (ex.: `E:\Games\Super Nintendo`) ou criar uma nova pasta antes de salvar.
