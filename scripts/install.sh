#!/bin/sh
# Instala ou atualiza o Capataz (linux-x64) a partir do pacote de release.
#
#   sh install.sh                      # no pacote extraido: instala os arquivos desta pasta
#   sh install.sh                      # ja instalado: baixa a release mais recente (pre-release inclusive) e troca
#   sh install.sh --version v0.1.0-beta.1
#   sh install.sh --tarball capataz-0.1.0-beta.1-linux-x64.tar.gz     # instala de um arquivo local
#
# Opcoes:
#   --install-dir DIR   onde instalar (padrao: $CAPATAZ_INSTALL_DIR ou ~/.local/opt/capataz)
#   --bin-dir DIR       onde criar o link "capataz" (padrao: ~/.local/bin); --no-link nao cria
#   --data-dir DIR      dados do Capataz (padrao: $Capataz__DataDirectory ou ${XDG_DATA_HOME:-~/.local/share}/capataz)
#   --url URL           servidor a parar e subir de novo (padrao: $CAPATAZ_URL ou http://127.0.0.1:5317)
#   --version TAG       release a instalar (v0.1.0-beta.1 ou 0.1.0-beta.1); implica baixar
#   --tarball FILE      instala deste .tar.gz local em vez de baixar
#   --github-repo O/R   repositorio no GitHub (padrao: DaviLuisSantos/capataz)
#   --no-restart        so troca os arquivos; nao para nem sobe o servidor
#   --force             reinicia mesmo com job em andamento (o job fica "interrupted"; capataz resume <id>)
#   --detached          grava o log em <data>/logs/update.log e o progresso em <data>/update-status.json
#
# Baixa so por HTTPS do GitHub e confere que o pacote traz o binario "capataz" antes de parar o servidor.
# POSIX sh; precisa de curl ou wget e de tar.

set -eu

GITHUB_REPO="DaviLuisSantos/capataz"
INSTALL_DIR="${CAPATAZ_INSTALL_DIR:-}"
BIN_DIR="${HOME:-}/.local/bin"
DATA_DIR="${Capataz__DataDirectory:-}"
URL="${CAPATAZ_URL:-http://127.0.0.1:5317}"
VERSION=""
TARBALL=""
LINK=1
RESTART=1
FORCE=0
DETACHED=0
WORK=""
STARTED_AT=""

usage() {
    sed -n '2,22p' "$0" | sed 's/^# \{0,1\}//'
}

while [ $# -gt 0 ]; do
    case "$1" in
        --install-dir) INSTALL_DIR="${2:?--install-dir precisa de um valor}"; shift 2 ;;
        --bin-dir) BIN_DIR="${2:?--bin-dir precisa de um valor}"; shift 2 ;;
        --data-dir) DATA_DIR="${2:?--data-dir precisa de um valor}"; shift 2 ;;
        --url) URL="${2:?--url precisa de um valor}"; shift 2 ;;
        --version) VERSION="${2:?--version precisa de um valor}"; shift 2 ;;
        --tarball) TARBALL="${2:?--tarball precisa de um valor}"; shift 2 ;;
        --github-repo) GITHUB_REPO="${2:?--github-repo precisa de um valor}"; shift 2 ;;
        --no-link) LINK=0; shift ;;
        --no-restart) RESTART=0; shift ;;
        --force) FORCE=1; shift ;;
        --detached) DETACHED=1; shift ;;
        -h|--help) usage; exit 0 ;;
        *) echo "Opcao desconhecida: $1" >&2; exit 2 ;;
    esac
done

[ -n "${HOME:-}" ] || { echo "HOME nao esta definido." >&2; exit 2; }
[ -n "$INSTALL_DIR" ] || INSTALL_DIR="$HOME/.local/opt/capataz"
[ -n "$DATA_DIR" ] || DATA_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/capataz"
URL="${URL%/}"

STATUS_PATH="$DATA_DIR/update-status.json"
STATE_PATH="$DATA_DIR/update.json"
LOG_DIR="$DATA_DIR/logs"
LOG_PATH="$LOG_DIR/update.log"

now() { date -u +%Y-%m-%dT%H:%M:%SZ; }
STARTED_AT="$(now)"

# Escapa \ e " para colocar um texto num JSON escrito a mao.
json() { printf '%s' "$1" | sed 's/\\/\\\\/g; s/"/\\"/g'; }

# Fase e mensagem: vai para o log e, no modo --detached, para update-status.json (lido por "capataz update").
status() {
    echo "==> $2"
    if [ "$DETACHED" -eq 1 ]; then
        mkdir -p "$DATA_DIR" 2>/dev/null || true
        printf '{"phase":"%s","message":"%s","pid":%s,"repo":"","installDir":"%s","startedAt":"%s","updatedAt":"%s","log":"%s"}\n' \
            "$1" "$(json "$2")" "$$" "$(json "$INSTALL_DIR")" "$STARTED_AT" "$(now)" "$(json "$LOG_PATH")" \
            > "$STATUS_PATH.tmp" 2>/dev/null && mv -f "$STATUS_PATH.tmp" "$STATUS_PATH" 2>/dev/null || true
    fi
}

cleanup() { [ -z "$WORK" ] || rm -rf "$WORK"; }
fail() {
    status failed "Falhou: $1"
    echo "Erro: $1" >&2
    cleanup
    exit 1
}
trap cleanup EXIT

if [ "$DETACHED" -eq 1 ]; then
    mkdir -p "$LOG_DIR"
    exec >>"$LOG_PATH" 2>&1
fi

# --- helpers de rede (so HTTPS do GitHub) -------------------------------------------------------------------

# Aceita https://github.com/..., https://api.github.com/... e o CDN *.githubusercontent.com.
github_url_ok() {
    case "$1" in
        https://github.com/*|https://api.github.com/*|https://*.githubusercontent.com/*) return 0 ;;
        *) return 1 ;;
    esac
}

# fetch URL [ARQUIVO]: sem ARQUIVO escreve na saida padrao. Redirecionamentos so para HTTPS.
fetch() {
    github_url_ok "$1" || fail "Endereco recusado (so HTTPS do GitHub): $1"
    if command -v curl >/dev/null 2>&1; then
        if [ $# -ge 2 ]; then
            curl -fsSL --proto '=https' --proto-redir '=https' --tlsv1.2 -A Capataz-Install -o "$2" "$1"
        else
            curl -fsSL --proto '=https' --proto-redir '=https' --tlsv1.2 -A Capataz-Install -H 'Accept: application/vnd.github+json' "$1"
        fi
    elif command -v wget >/dev/null 2>&1; then
        if [ $# -ge 2 ]; then
            wget -q --https-only -U Capataz-Install -O "$2" "$1"
        else
            wget -q --https-only -U Capataz-Install -O - "$1"
        fi
    else
        fail "Preciso de curl ou wget para baixar o pacote."
    fi
}

# Servidor respondendo? (loopback, sem proxy)
healthy() {
    if command -v curl >/dev/null 2>&1; then
        curl -fs --noproxy '*' -m 2 "$URL/health" >/dev/null 2>&1
    elif command -v wget >/dev/null 2>&1; then
        wget -q -T 2 -O /dev/null "$URL/health" >/dev/null 2>&1
    else
        return 1
    fi
}

stop_server() {
    if command -v curl >/dev/null 2>&1; then
        curl -fs --noproxy '*' -m 5 -X POST "$URL/admin/stop" >/dev/null 2>&1 || true
    else
        wget -q -T 5 --post-data='' -O /dev/null "$URL/admin/stop" >/dev/null 2>&1 || true
    fi
}

running_jobs() {
    if command -v curl >/dev/null 2>&1; then
        curl -fs --noproxy '*' -m 5 "$URL/jobs" 2>/dev/null | grep -c '"isTerminal" *: *false' || true
    else
        wget -q -T 5 -O - "$URL/jobs" 2>/dev/null | grep -c '"isTerminal" *: *false' || true
    fi
}

# --- origem do pacote ---------------------------------------------------------------------------------------

SCRIPT_DIR=""
if [ -f "$0" ]; then
    SCRIPT_DIR="$(cd "$(dirname "$0")" 2>/dev/null && pwd)" || SCRIPT_DIR=""
fi
INSTALL_ABS="$(mkdir -p "$INSTALL_DIR" && cd "$INSTALL_DIR" && pwd)"

WORK="$(mktemp -d "${TMPDIR:-/tmp}/capataz-install.XXXXXX")"
PKG="$WORK/pkg"
mkdir -p "$PKG"

status starting "Instalando o Capataz em $INSTALL_ABS"

if [ -z "$TARBALL" ] && [ -z "$VERSION" ] && [ -n "$SCRIPT_DIR" ] && [ -f "$SCRIPT_DIR/capataz" ] && [ "$SCRIPT_DIR" != "$INSTALL_ABS" ]; then
    # Rodando do pacote ja extraido: instala os arquivos desta pasta.
    SOURCE_DIR="$SCRIPT_DIR"
    status installing "Usando o pacote em $SOURCE_DIR"
else
    if [ -z "$TARBALL" ]; then
        status downloading "Procurando a release em github.com/$GITHUB_REPO"
        RELEASES="$WORK/releases.json"
        fetch "https://api.github.com/repos/$GITHUB_REPO/releases?per_page=30" "$RELEASES" || fail "Nao consegui listar as releases de $GITHUB_REPO."
        # /releases/latest ignora pre-releases; a lista vem da mais nova para a mais antiga: vale a primeira.
        if [ -n "$VERSION" ]; then
            case "$VERSION" in v*) TAG="$VERSION" ;; *) TAG="v$VERSION" ;; esac
        else
            TAG="$(grep -o '"tag_name" *: *"[^"]*"' "$RELEASES" | head -n 1 | sed 's/.*: *"\(.*\)"/\1/')"
        fi
        [ -n "$TAG" ] || fail "Nenhuma release publicada em $GITHUB_REPO."
        TAG_RE="$(printf '%s' "$TAG" | sed 's/[.[\*^$/]/\\&/g')"
        ASSET_URL="$(grep -o "\"browser_download_url\" *: *\"https://github.com/[^\"]*/releases/download/$TAG_RE/[^\"/]*linux-x64\.tar\.gz\"" "$RELEASES" \
            | head -n 1 | sed 's/.*: *"\(.*\)"/\1/')"
        [ -n "$ASSET_URL" ] || fail "A release $TAG nao tem o pacote capataz-<versao>-linux-x64.tar.gz."
        status downloading "Baixando $ASSET_URL"
        TARBALL="$WORK/capataz-linux-x64.tar.gz"
        fetch "$ASSET_URL" "$TARBALL" || fail "O download falhou."
    else
        [ -f "$TARBALL" ] || fail "--tarball nao existe: $TARBALL"
    fi

    # O pacote precisa trazer "capataz" na raiz e nenhum caminho que escape da pasta de destino.
    LIST="$(tar -tzf "$TARBALL" 2>/dev/null)" || fail "O arquivo nao e um tar.gz valido: $TARBALL"
    if printf '%s\n' "$LIST" | grep -Eq '(^/|(^|/)\.\.(/|$))'; then
        fail "O pacote tem um caminho invalido; nada foi alterado."
    fi
    if tar -tvzf "$TARBALL" 2>/dev/null | grep -Eq '^[lh]'; then
        fail "O pacote tem links; nada foi alterado."
    fi
    printf '%s\n' "$LIST" | grep -Eqx '(\./)?capataz' || fail "O pacote nao contem o binario capataz; nada foi alterado."
    tar -xzf "$TARBALL" -C "$PKG" || fail "Nao consegui extrair o pacote."
    [ -f "$PKG/capataz" ] || fail "O pacote nao contem o binario capataz; nada foi alterado."
    SOURCE_DIR="$PKG"
fi

[ -f "$SOURCE_DIR/capataz" ] || fail "Nao achei o binario capataz em $SOURCE_DIR."

# --- instalar (o binario antigo, mesmo em uso, e trocado por rename: um mv por cima nao toca o arquivo aberto) ---

was_running=0
if healthy; then was_running=1; fi

status installing "Copiando os arquivos para $INSTALL_ABS"
install_file() { # origem nome modo
    [ -f "$1" ] || return 0
    cp "$1" "$INSTALL_ABS/$2.new" && chmod "$3" "$INSTALL_ABS/$2.new" && mv -f "$INSTALL_ABS/$2.new" "$INSTALL_ABS/$2" \
        || fail "Nao consegui instalar $2 em $INSTALL_ABS."
}
install_file "$SOURCE_DIR/capataz" capataz 755
install_file "$SOURCE_DIR/install.sh" install.sh 755
install_file "$SOURCE_DIR/LICENSE" LICENSE 644

if [ "$LINK" -eq 1 ]; then
    mkdir -p "$BIN_DIR"
    if [ -e "$BIN_DIR/capataz" ] && [ ! -L "$BIN_DIR/capataz" ]; then
        echo "Aviso: $BIN_DIR/capataz ja existe e nao e um link; deixei como esta."
    else
        ln -sf "$INSTALL_ABS/capataz" "$BIN_DIR/capataz"
    fi
fi

# O proximo "capataz update" acha esta pasta; nao ha checkout (repo vazio).
mkdir -p "$DATA_DIR"
printf '{"repo":"","installDir":"%s","source":"release","updatedAt":"%s"}\n' "$(json "$INSTALL_ABS")" "$STARTED_AT" > "$STATE_PATH"

# --- reiniciar -----------------------------------------------------------------------------------------------

if [ "$RESTART" -eq 0 ] || [ "$was_running" -eq 0 ]; then
    if [ "$was_running" -eq 0 ]; then
        status done "Capataz instalado em $INSTALL_ABS. Inicie com: capataz serve"
    else
        status done "Arquivos instalados em $INSTALL_ABS; o servidor nao foi reiniciado (--no-restart)."
    fi
    exit 0
fi

# Destacado (chamado por "capataz update" ou pelo servidor, que ja esperou os jobs) reinicia sem perguntar, como o .ps1.
if [ "$FORCE" -eq 0 ] && [ "$DETACHED" -eq 0 ]; then
    jobs_running="$(running_jobs)"
    if [ "${jobs_running:-0}" -gt 0 ]; then
        status cancelled "Ha $jobs_running job(s) em andamento; a versao nova esta instalada e vale no proximo inicio. Use --force para reiniciar agora."
        exit 0
    fi
fi

status stopping "Parando o servidor em $URL"
stop_server
i=0
while healthy && [ "$i" -lt 60 ]; do
    sleep 1
    i=$((i + 1))
done
healthy && fail "O servidor nao parou em 60 s (pare-o e rode capataz serve)."

# Um supervisor (systemd, por exemplo) pode ter subido o servidor de novo sozinho.
sleep 2
if healthy; then
    status done "Capataz atualizado; o servidor ja foi reiniciado por outro processo em $URL"
    exit 0
fi

status starting-server "Subindo capataz serve em segundo plano"
nohup "$INSTALL_ABS/capataz" serve >/dev/null 2>&1 &
i=0
until healthy; do
    i=$((i + 1))
    [ "$i" -le 60 ] || fail "O servidor nao respondeu em $URL/health em 60 s."
    sleep 1
done
status done "Capataz atualizado e rodando em $URL"
