"""Dumps every tab of an xlsx export to CSV: cached values, formulas and hyperlinks.

usage: python -I dump_tabs.py <workbook.xlsx> <outDir>
"""
import csv
import json
import os
import re
import sys

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), 'pylib'))

import openpyxl

SAFE = re.compile(r'[^A-Za-z0-9_.-]+')


def slug(name):
    return SAFE.sub('_', name).strip('_')


def write_grid(path, rows):
    with open(path, 'w', newline='', encoding='utf-8') as f:
        csv.writer(f).writerows(rows)


def trimmed(ws):
    rows = []
    last_row = 0
    last_col = 0
    for r, row in enumerate(ws.iter_rows(values_only=True), start=1):
        cells = ['' if v is None else v for v in row]
        for c in range(len(cells), 0, -1):
            if cells[c - 1] != '':
                last_col = max(last_col, c)
                last_row = r
                break
        rows.append(cells)
    return [row[:last_col] + [''] * (last_col - len(row)) for row in rows[:last_row]]


def main():
    book_path, out_dir = sys.argv[1], sys.argv[2]
    os.makedirs(out_dir, exist_ok=True)
    values = openpyxl.load_workbook(book_path, data_only=True)
    formulas = openpyxl.load_workbook(book_path, data_only=False)
    index = []
    for ws in values.worksheets:
        name = slug(ws.title)
        grid = trimmed(ws)
        write_grid(os.path.join(out_dir, name + '.values.csv'), grid)
        fws = formulas[ws.title]
        formula_cells = []
        links = []
        for row in fws.iter_rows():
            for cell in row:
                if isinstance(cell.value, str) and cell.value.startswith('='):
                    formula_cells.append([cell.coordinate, cell.value])
                if cell.hyperlink is not None and (cell.hyperlink.target or cell.hyperlink.location):
                    links.append([cell.coordinate, cell.hyperlink.target or '#' + cell.hyperlink.location])
        write_grid(os.path.join(out_dir, name + '.formulas.csv'), formula_cells)
        write_grid(os.path.join(out_dir, name + '.links.csv'), links)
        tables = [{'name': t.name, 'displayName': t.displayName, 'ref': t.ref,
                   'columns': [c.name for c in t.tableColumns]} for t in fws.tables.values()]
        index.append({
            'tab': ws.title, 'file': name, 'state': ws.sheet_state,
            'rows': len(grid), 'cols': len(grid[0]) if grid else 0,
            'formulas': len(formula_cells), 'links': len(links),
            'merged': [str(m) for m in fws.merged_cells.ranges][:400],
            'hiddenRows': sorted(r for r, d in fws.row_dimensions.items() if d.hidden)[:400],
            'hiddenCols': sorted(c for c, d in fws.column_dimensions.items() if d.hidden),
            'tables': tables,
        })
        print(ws.title, len(grid), 'rows', len(formula_cells), 'formulas', len(links), 'links', flush=True)
    names = {n: str(d.attr_text) for n, d in formulas.defined_names.items()}
    with open(os.path.join(out_dir, '_index.json'), 'w', encoding='utf-8') as f:
        json.dump({'tabs': index, 'definedNames': names}, f, indent=1)


if __name__ == '__main__':
    main()
