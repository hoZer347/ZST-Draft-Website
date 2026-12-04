"""A throwaway data root for one test, so no test reads or writes the real season history."""
import contextlib
import io
import json
import os
import shutil
import tempfile
import unittest

import paths

MINUTE = '2024-07-07T00:{:02d}:00+00:00'


def at(minute):
    return MINUTE.format(minute)


def log_of(first, second, winner=None, fainted=(), extra=()):
    """A battle log: each side is (player name, [species]); fainted lists sides, once per faint."""
    lines = []
    for side, (name, mons) in (('p1', first), ('p2', second)):
        lines.append(f'|player|{side}|{name}|1|')
        lines.append(f'|teamsize|{side}|{len(mons)}')
        lines += [f'|poke|{side}|{mon}, L50|item' for mon in mons]
    lines += ['|start', '|turn|1']
    lines += [f'|faint|{side}a: someone' for side in fainted]
    lines += list(extra)
    if winner:
        lines.append(f'|win|{winner}')
    return '\n'.join(lines)


class DataRootCase(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.mkdtemp(prefix='history-test-')
        self.addCleanup(shutil.rmtree, self.root, True)
        previous = os.environ.get(paths.DATA_ROOT_VARIABLE)
        os.environ[paths.DATA_ROOT_VARIABLE] = self.root
        self.addCleanup(self.restore, previous)

    @staticmethod
    def restore(previous):
        if previous is None:
            os.environ.pop(paths.DATA_ROOT_VARIABLE, None)
        else:
            os.environ[paths.DATA_ROOT_VARIABLE] = previous

    def write(self, value, *parts):
        path = os.path.join(self.root, *parts)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, 'w', encoding='utf-8') as f:
            json.dump(value, f)
        return path

    def read(self, *parts):
        with open(os.path.join(self.root, *parts), encoding='utf-8') as f:
            return json.load(f)

    def replay(self, replay_id, log, uploaded=None):
        self.write({'id': replay_id, 'formatid': 'gen9test', 'uploadtime': uploaded, 'log': log},
                   'replays', 'cache', replay_id + '.json')


@contextlib.contextmanager
def quiet():
    """Swallows what a script prints, on a stream that can be reconfigured like the real one."""
    with contextlib.redirect_stdout(io.TextIOWrapper(io.BytesIO(), encoding='utf-8')):
        yield
