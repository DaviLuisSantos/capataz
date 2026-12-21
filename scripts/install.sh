#!/bin/sh
# Instala ou atualiza o Capataz (linux-x64) a partir do pacote de release.
#
#   sh install.sh                      # no pacote extraido: instala os arquivos desta pasta
#   sh install.sh                      # ja instalado: delega a "capataz update --wait"
#   sh install.sh --version v0.1.0-beta.1
#   sh install.sh --tarball capataz-0.1.0-beta.1-linux-x64.tar.gz     # instala de um arquivo local
#
# Opcoes:
#   --install-dir DIR   onde instalar (padrao: $CAPATAZ_INSTALL_DIR ou ~/.local/opt/capataz)
#   --bin-dir DIR       onde criar o link "capataz" (padrao: ~/.local/bin); --no-link nao cria
#   --data-dir DIR      dados do Capataz (padrao: $Capataz__DataDirectory ou ${XDG_DATA_HOME:-~/.local/share}/capataz)
#   --url URL           servidor a parar e subir de novo (padrao: $CAPATAZ_URL ou http://127.0.0.1:5317)
#   --channel CANAL     stable (so releases finais) ou beta (inclui pre-releases; padrao: $CAPATAZ_CHANNEL ou beta)
#   --version TAG       release a instalar (v0.1.0-beta.1 ou 0.1.0-beta.1); implica baixar
#   --tarball FILE      instala deste .tar.gz local em vez de baixar
#   --github-repo O/R   repositorio no GitHub (padrao: DaviLuisSantos/capataz)
#   --no-restart        so troca os arquivos; nao para nem sobe o servidor
#   --force             reinicia mesmo com job em andamento (o job fica "interrupted"; capataz resume <id>)
#   --detached          grava o log em <data>/logs/update.log e o progresso em <data>/update-status.json
#
# Baixa so por HTTPS do GitHub, confere o sha256 (SHA256SUMS da release) e que o pacote traz o binario "capataz"
# antes de parar o servidor.
# POSIX sh; precisa de curl ou wget e de tar.

set -eu

GITHUB_REPO="DaviLuisSantos/capataz"
INSTALL_DIR="${CAPATAZ_INSTALL_DIR:-}"
BIN_DIR="${HOME:-}/.local/bin"
DATA_DIR="${Capataz__DataDirectory:-}"
URL="${CAPATAZ_URL:-http://127.0.0.1:5317}"
VERSION=""
CHANNEL="${CAPATAZ_CHANNEL:-beta}"
TARBALL=""
LINK=1
RESTART=1
FORCE=0
DETACHED=0
WORK=""
STARTED_AT=""

usage() {
    sed -n '2,24p' "$0" | sed 's/^# \{0,1\}//'
}

while [ $# -gt 0 ]; do
    case "$1" in
        --install-dir) INSTALL_DIR="${2:?--install-dir precisa de um valor}"; shift 2 ;;
        --bin-dir) BIN_DIR="${2:?--bin-dir precisa de um valor}"; shift 2 ;;
        --data-dir) DATA_DIR="${2:?--data-dir precisa de um valor}"; shift 2 ;;
        --url) URL="${2:?--url precisa de um valor}"; shift 2 ;;
        --version) VERSION="${2:?--version precisa de um valor}"; shift 2 ;;
        --channel) CHANNEL="${2:?--channel precisa de um valor}"; shift 2 ;;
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
case "$CHANNEL" in stable|beta) ;; *) echo "--channel deve ser stable ou beta." >&2; exit 2 ;; esac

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

# sha256 de um arquivo (sha256sum ou shasum -a 256).
sha256_of() {
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$1" | awk '{print $1}'
    elif command -v shasum >/dev/null 2>&1; then
        shasum -a 256 "$1" | awk '{print $1}'
    else
        return 1
    fi
}

# Le a lista de releases (JSON do GitHub) e imprime a tag da maior versao SemVer permitida pelo canal.
# Ignora draft; no canal stable ignora prerelease. Os campos tag_name, draft e prerelease vem nessa ordem.
pick_tag() { # arquivo canal
    # A API devolve o JSON numa linha so: um campo por linha antes do awk.
    tr ',' '\n' < "$1" | awk -v channel="$2" '
    function parse(v, p,   i, core, pre, n) {
        sub(/^v/, "", v); sub(/\+.*/, "", v)
        i = index(v, "-")
        if (i > 0) { core = substr(v, 1, i - 1); pre = substr(v, i + 1) } else { core = v; pre = "" }
        n = split(core, p, ".")
        p["n"] = n; p["pre"] = pre
    }
    function cmp(a, b,   pa, pb, i, na, nb, x, y, ia, ib, xn, yn) {
        parse(a, pa); parse(b, pb)
        na = pa["n"]; nb = pb["n"]
        for (i = 1; i <= (na > nb ? na : nb); i++) {
            x = (i <= na) ? pa[i] + 0 : 0; y = (i <= nb) ? pb[i] + 0 : 0
            if (x != y) return x > y ? 1 : -1
        }
        if (pa["pre"] == "" && pb["pre"] == "") return 0
        if (pa["pre"] == "") return 1
        if (pb["pre"] == "") return -1
        na = split(pa["pre"], ia, "."); nb = split(pb["pre"], ib, ".")
        for (i = 1; i <= (na < nb ? na : nb); i++) {
            xn = (ia[i] ~ /^[0-9]+$/); yn = (ib[i] ~ /^[0-9]+$/)
            if (xn && yn) { if (ia[i] + 0 != ib[i] + 0) return (ia[i] + 0 > ib[i] + 0) ? 1 : -1 }
            else if (xn) return -1
            else if (yn) return 1
            else if (ia[i] != ib[i]) return ia[i] > ib[i] ? 1 : -1
        }
        if (na != nb) return na > nb ? 1 : -1
        return 0
    }
    /^[[{ ]*"tag_name" *:/ { t = $0; sub(/.*"tag_name" *: *"/, "", t); sub(/".*/, "", t); tag = t; draft = ""; next }
    /^ *"draft" *:/ && tag != "" { draft = ($0 ~ /true/) ? "1" : "0"; next }
    /^ *"prerelease" *:/ && tag != "" {
        pre = ($0 ~ /true/)
        if (draft != "1" && (channel == "beta" || !pre)) {
            if (best == "" || cmp(tag, best) > 0) best = tag
        }
        tag = ""; next
    }
    END { if (best != "") print best }
    '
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
    # Ja instalado e sem pedido de versao/arquivo: quem atualiza e o proprio "capataz update".
    if [ -z "$TARBALL" ] && [ -z "$VERSION" ] && [ "$DETACHED" -eq 0 ] && [ -x "$INSTALL_ABS/capataz" ]; then
        cleanup
        if [ "$FORCE" -eq 1 ]; then
            exec "$INSTALL_ABS/capataz" update --wait --channel "$CHANNEL" --force
        fi
        exec "$INSTALL_ABS/capataz" update --wait --channel "$CHANNEL"
    fi
    if [ -z "$TARBALL" ]; then
        status downloading "Procurando a release em github.com/$GITHUB_REPO"
        RELEASES="$WORK/releases.json"
        fetch "https://api.github.com/repos/$GITHUB_REPO/releases?per_page=30" "$RELEASES" || fail "Nao consegui listar as releases de $GITHUB_REPO."
        # /releases/latest ignora pre-releases: escolhe a maior versao SemVer do canal (stable = so finais).
        if [ -n "$VERSION" ]; then
            case "$VERSION" in v*) TAG="$VERSION" ;; *) TAG="v$VERSION" ;; esac
        else
            TAG="$(pick_tag "$RELEASES" "$CHANNEL")"
        fi
        [ -n "$TAG" ] || fail "Nenhuma release do canal $CHANNEL publicada em $GITHUB_REPO."
        TAG_RE="$(printf '%s' "$TAG" | sed 's/[.[\*^$/]/\\&/g')"
        ASSET_URL="$(grep -o "\"browser_download_url\" *: *\"https://github.com/[^\"]*/releases/download/$TAG_RE/[^\"/]*linux-x64\.tar\.gz\"" "$RELEASES" \
            | head -n 1 | sed 's/.*: *"\(.*\)"/\1/')"
        [ -n "$ASSET_URL" ] || fail "A release $TAG nao tem o pacote capataz-<versao>-linux-x64.tar.gz."
        status downloading "Baixando $ASSET_URL"
        TARBALL="$WORK/capataz-linux-x64.tar.gz"
        fetch "$ASSET_URL" "$TARBALL" || fail "O download falhou."

        SUMS_URL="$(grep -o "\"browser_download_url\" *: *\"https://github.com/[^\"]*/releases/download/$TAG_RE/SHA256SUMS\"" "$RELEASES" \
            | head -n 1 | sed 's/.*: *"\(.*\)"/\1/')"
        [ -n "$SUMS_URL" ] || fail "A release $TAG nao tem o arquivo SHA256SUMS; nao da para conferir o pacote."
        fetch "$SUMS_URL" "$WORK/SHA256SUMS" || fail "Nao consegui baixar o SHA256SUMS."
        ASSET_NAME="${ASSET_URL##*/}"
        EXPECTED="$(awk -v n="$ASSET_NAME" '{f=$2; sub(/^\*/, "", f)} f == n {print tolower($1); exit}' "$WORK/SHA256SUMS")"
        [ -n "$EXPECTED" ] || fail "O SHA256SUMS nao lista $ASSET_NAME."
        ACTUAL="$(sha256_of "$TARBALL")" || fail "Preciso de sha256sum ou shasum para conferir o pacote."
        if [ "$ACTUAL" != "$EXPECTED" ]; then
            rm -f "$TARBALL"
            fail "O sha256 de $ASSET_NAME nao confere (esperado $EXPECTED, obtido $ACTUAL); nada foi alterado."
        fi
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
    case ":${PATH:-}:" in
        *":$BIN_DIR:"*) ;;
        *) echo "Aviso: $BIN_DIR nao esta no PATH. Acrescente ao ~/.profile: export PATH=\"$BIN_DIR:\$PATH\"" ;;
    esac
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
