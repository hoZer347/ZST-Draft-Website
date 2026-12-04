"""Reads the per-tab CSV dumps dump_tabs.py writes for one workbook."""
import csv
import json
import os
import re

import paths

CELL = re.compile(r'^([A-Z]+)([0-9]+)$')
LETTERS = 26


def column_index(letters):
    index = 0
    for letter in letters:
        index = index * LETTERS + ord(letter) - ord('A') + 1
    return index - 1


def column_letters(index):
    letters = ''
    index += 1
    while index:
        index, remainder = divmod(index - 1, LETTERS)
        letters = chr(ord('A') + remainder) + letters
    return letters


def cell_name(row, column):
    """The A1 name of a zero-based row and column."""
    return f'{column_letters(column)}{row + 1}'


def cell_position(name):
    """The zero-based (row, column) of an A1 name."""
    letters, number = CELL.match(name).groups()
    return int(number) - 1, column_index(letters)


class Book:
    """One workbook's dumped tabs: 'sheet' is the public season sheet, 'backend-sheet' its ZSTDB source."""

    def __init__(self, season, book):
        self.season = season
        self.book = book
        self.folder = os.path.join(paths.season_dir(season), 'raw', book, 'tabs')
        with open(os.path.join(self.folder, '_index.json'), encoding='utf-8') as f:
            self.index = json.load(f)
        self._files = {tab['tab']: tab['file'] for tab in self.index['tabs']}

    def tabs(self):
        return list(self._files)

    def _read(self, tab, kind):
        with open(os.path.join(self.folder, f'{self._files[tab]}.{kind}.csv'), encoding='utf-8', newline='') as f:
            return list(csv.reader(f))

    def values(self, tab):
        """The tab's cached cell values as a grid of strings, rows[row][column]."""
        return self._read(tab, 'values')

    def formulas(self, tab):
        """{cell name: formula} for every formula cell."""
        return {row[0]: row[1] for row in self._read(tab, 'formulas')}

    def links(self, tab):
        """{cell name: url} for every hyperlinked cell."""
        return {row[0]: row[1] for row in self._read(tab, 'links')}

    def source(self, tab, row, column):
        """Where a value came from, for manifests and gap reports."""
        return {'kind': 'sheet', 'book': self.book, 'tab': tab, 'cell': cell_name(row, column)}
