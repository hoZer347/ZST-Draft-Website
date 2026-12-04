"""Where the season history lives on this machine, and where the repo is."""
import os
import re

DATA_ROOT_VARIABLE = 'DRAFTLEAGUE_DATA'
DATA_FOLDER = 'DraftLeague'
SOURCES_FILE = 'sources.json'
DUMP_SUFFIX = '.json'
SECRETS_PROJECT = os.path.join('server', 'DraftLeague.Web.csproj')


def repo_root():
    return os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))


def data_root():
    return os.environ.get(DATA_ROOT_VARIABLE) or os.path.join(os.environ['LOCALAPPDATA'], DATA_FOLDER)


def seasons_root():
    return os.path.join(data_root(), 'seasons')


def season_dir(slug):
    return os.path.join(seasons_root(), slug)


def discord_dir():
    return os.path.join(data_root(), 'discord')


def discord_dumps():
    """Every dump file in the raw Discord folder, which also holds a folder of attachments."""
    raw = os.path.join(discord_dir(), 'raw')
    return [os.path.join(raw, name) for name in sorted(os.listdir(raw)) if name.endswith(DUMP_SUFFIX)]


def sources_path():
    return os.path.join(data_root(), SOURCES_FILE)


def user_secrets_path():
    with open(os.path.join(repo_root(), SECRETS_PROJECT), encoding='utf-8') as f:
        secrets_id = re.search(r'<UserSecretsId>([^<]+)</UserSecretsId>', f.read()).group(1)
    return os.path.join(os.environ['APPDATA'], 'Microsoft', 'UserSecrets', secrets_id, 'secrets.json')
