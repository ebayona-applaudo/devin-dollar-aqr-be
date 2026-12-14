import json
import re
import subprocess
import sys
from pathlib import Path

SECRET_KEY = re.compile(r"secret|password|app[_-]?key|totp|api[_-]?key", re.IGNORECASE)
PLACEHOLDER = re.compile(r"\$\{[^{}\r\n]+\}")
CONNECTION_PASSWORD = re.compile(
    r"""(?:^|;)\s*(?:password|pwd)\s*=\s*("(?:[^"]|"")*"|'(?:[^']|'')*'|[^;]*)""",
    re.IGNORECASE,
)
JSON_COMMENT = r"//[^\n]*|/\*[\s\S]*?\*/"
JSON_TOKEN = re.compile(
    rf'(?P<string>"(?:[^"\\]|\\.)*")|{JSON_COMMENT}|[{{}}\[\]]|'
    r"(?P<number>-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?)|true|false|null"
)
JSON_GAP = rf"\s*(?:(?:{JSON_COMMENT})\s*)*"
JSON_VALUE = re.compile(rf"{JSON_GAP}:{JSON_GAP}")
ENV_ASSIGNMENT = re.compile(
    r"""\s*(?:export\s+)?([\w.-]+)\s*=\s*("(?:[^"\\]|\\.)*"|'[^']*'|[^#]*?)\s*(?:#.*)?"""
)


def unquote(value):
    value = value.strip()
    if len(value) >= 2 and value[0] in ('"', "'") and value[-1] == value[0]:
        return value[1:-1].strip()
    return value


def literal(value):
    return bool(value.strip()) and not PLACEHOLDER.fullmatch(value.strip())


def connection_password(value):
    return any(literal(unquote(match[1])) for match in CONNECTION_PASSWORD.finditer(value))


def env_violations(source):
    for line, text in enumerate(source.splitlines(), 1):
        if match := ENV_ASSIGNMENT.fullmatch(text):
            key, value = match.groups()
            value = unquote(value)
            if (SECRET_KEY.search(key) and literal(value)) or connection_password(value):
                yield line


def json_violations(source):
    containers = []
    secret_key = False
    for token in JSON_TOKEN.finditer(source):
        raw = token[0]
        if raw.startswith("/"):
            continue
        secret_value = secret_key or (bool(containers) and containers[-1])
        secret_key = False
        if raw == "[":
            containers.append(secret_value)
        elif raw == "{":
            containers.append(False)
        elif raw in ("]", "}"):
            if containers:
                containers.pop()
        elif token.lastgroup == "string":
            value = json.loads(raw)
            if JSON_VALUE.match(source, token.end()):
                secret_key = bool(SECRET_KEY.search(value)) and not value.lower().endswith("policy")
                continue
            if (secret_value and literal(value)) or connection_password(value):
                yield source.count("\n", 0, token.start()) + 1
        elif token.lastgroup == "number" and secret_value:
            yield source.count("\n", 0, token.start()) + 1


result = subprocess.run(
    [
        "git", "grep", "-Ilz", "-e", "^", "--",
        ":(glob,icase)**/appsettings*.json",
        ":(glob,icase)**/*realm*.json",
        ":(glob,icase)**/realms/**/*.json",
        ":(glob)**/.env",
        ":(glob)**/.env.*",
        ":(exclude,glob)scripts/rule-samples/**",
    ],
    stdout=subprocess.PIPE,
)
if result.returncode not in (0, 1):
    sys.exit(result.returncode)

failed = False
for filename in filter(None, result.stdout.split(b"\0")):
    path = Path(filename.decode())
    source = path.read_text(encoding="utf-8-sig")
    scanner = env_violations if path.name.startswith(".env") else json_violations
    for line in scanner(source):
        print(f"{path}:{line}: secrets: use an empty value or a ${{...}} placeholder", file=sys.stderr)
        failed = True
sys.exit(failed)
