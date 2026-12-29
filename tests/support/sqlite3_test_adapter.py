#!/usr/bin/env python3
"""Test-only subset of sqlite3 CLI for backup drills when native CLI is unavailable.

Never put this on a production PATH. Uses the host Python SQLite library.
"""
import sqlite3
import sys
from pathlib import Path


def main(args):
    readonly = bool(args and args[0] == '-readonly')
    if readonly:
        args = args[1:]
    if len(args) < 2:
        raise ValueError('Expected database and SQL or backup command')
    path, *commands = args
    if readonly:
        db = sqlite3.connect(Path(path).resolve().as_uri() + '?mode=ro', uri=True, isolation_level=None)
    else:
        db = sqlite3.connect(path, isolation_level=None)
    try:
        for command in commands:
            if command.startswith('.timeout '):
                db.execute('PRAGMA busy_timeout=' + str(int(command.split()[1])))
            elif command.startswith('.backup '):
                destination = sqlite3.connect(command[len('.backup '):], isolation_level=None)
                try:
                    db.backup(destination)
                finally:
                    destination.close()
            elif command.startswith('.'):
                raise ValueError('Unsupported test adapter command')
            elif ';' in command and command.strip().count(';') > 1:
                db.executescript(command)
            else:
                for row in db.execute(command):
                    print('|'.join('' if value is None else str(value) for value in row))
    finally:
        db.close()


if __name__ == '__main__':
    try:
        main(sys.argv[1:])
    except (ValueError, sqlite3.Error, OSError) as error:
        print(f'test sqlite adapter: {error}', file=sys.stderr)
        sys.exit(1)
