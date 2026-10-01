"""Split a Bash or PowerShell command line into statements of words. Pure text, no filesystem.

    statements(text, shell) -> [Stmt(words, subs), ...]      shell is "bash" or "pwsh"

A Stmt is one simple command: its words with the quotes already removed, plus the statements found
inside $(...) and backticks, already parsed (the caller walks them first, they run first). $(...) is
parsed by this scanner itself, so a heredoc, a quote or a parenthesis inside it cannot end it early.
What it knows:

  - quoting: '...', "...", $'...' (bash); '...' with '' and "..." with "" or a backtick (pwsh);
    a backslash escape in bash only before a space, quote, $, backtick or a shell metacharacter
    (a Windows path pasted into Git Bash stays whole);
  - statement breaks: ; && || | newline, bash &, parentheses, braces (pwsh always, bash standalone);
  - redirections (dropped, with their target word), bash heredocs (the body is skipped), PowerShell
    here-strings (@' ... '@), comments;
  - the call operator & at the start of a PowerShell statement;
  - simple variables: NAME=literal / $NAME = 'literal' is remembered and $NAME / ${NAME} is
    replaced by it later in the same text, and a statement that is just $NAME is re-read as the
    command it holds (the "G='git -C x'; $G commit" idiom). Anything else with an expansion is
    flagged dyn=True: its text is a placeholder and callers must not trust it.

It is linear in the text and bounded: SCAN_MAX characters are read, MAX_UNITS words/statements are
produced, and nesting stops at MAX_DEPTH. It never raises on text input.
"""

import re

SCAN_MAX = 1 << 17      # characters of a command that are read
MAX_UNITS = 50000       # words + injected characters/8, per command (all nesting levels share it)
MAX_DEPTH = 3           # $(...), bash -c '...' and friends, nested this deep
MAX_VARS = 64

_MENTIONS_RE = re.compile(r"(?i)\b(?:git|gh)\b")

_PLAIN_BASH = re.compile(r"[^\s;&|()<>'\"\\`$]+")
_PLAIN_PWSH = re.compile(r"[^\s;&|(){}<>'\"`$]+")
_DQ_BASH = re.compile(r"[^\"\\$`]+")
_DQ_PWSH = re.compile(r"[^\"`$]+")
_VAR_BASH = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
_VAR_PWSH = re.compile(r"(?:[A-Za-z_][A-Za-z0-9_]*:)?[A-Za-z_][A-Za-z0-9_]*")
_PAREN = re.compile(r"[()'\"\\]")
_REDIR = re.compile(r"(?:\d+|&)?(?:<<<|<<-?|>>|>\||>|<)(?:&(?:\d+|-))?")
_HERE_OPEN = re.compile(r"[ \t]*\r?\n")
_ASSIGN_AHEAD = re.compile(r"[ \t]*=(?!=)")
_BASH_ASSIGN = re.compile(r"^([A-Za-z_][A-Za-z0-9_]*)=(.*)$", re.S)
_PWSH_ASSIGN = re.compile(r"^\$([A-Za-z_][A-Za-z0-9_]*)=(.*)$", re.S)
_PWSH_TARGET = re.compile(r"^\$([A-Za-z_][A-Za-z0-9_]*)$")
_BASH_ESCAPABLE = " \t\"'$`;&|()<>#\n"
_PREFIX_KEEPS_VAR = frozenset(("&", ".", "command", "exec", "time", "env", "sudo", "nohup", "!"))


def mentions(text):
    """Cheap pre-test: does the command say git or gh at all? Nothing else is worth parsing."""
    return bool(_MENTIONS_RE.search(text[:SCAN_MAX]))


class Word(object):
    __slots__ = ("text", "dyn", "quoted", "whole")

    def __init__(self, text, dyn=False, quoted=False, whole=None):
        self.text = text      # quotes removed; known variables replaced; dyn words hold a placeholder
        self.dyn = dyn        # holds an expansion that could not be resolved
        self.quoted = quoted  # any part was quoted or escaped
        self.whole = whole    # the name, when the whole word was one known $NAME


class Stmt(object):
    __slots__ = ("words", "subs")

    def __init__(self, words, subs):
        self.words = words    # [Word]
        self.subs = subs      # [[Stmt, ...], ...] one list per $(...) or backtick


class _Scanner(object):
    def __init__(self, text, shell, budget, depth=0, start=0, sub=False):
        self.s = text[:SCAN_MAX]
        self.n = len(self.s)
        self.i = start
        self.sub = sub                # scanning the inside of $( ... ): stop at its closing ')'
        self.paren = 0
        self.pwsh = shell == "pwsh"
        self.shell = shell
        self.budget = budget          # [units left], shared with nested scanners
        self.depth = depth
        self.vars = {}
        self.words = []
        self.subs = []
        self.stmts = []
        self.pending = []             # bash heredocs waiting for the end of the line
        self.plain = _PLAIN_PWSH if self.pwsh else _PLAIN_BASH
        self.dq = _DQ_PWSH if self.pwsh else _DQ_BASH
        self.var_re = _VAR_PWSH if self.pwsh else _VAR_BASH

    # ---- statements -------------------------------------------------------------------------

    def _end(self):
        if self.words or self.subs:
            self._assign()
            self.stmts.append(Stmt(self.words, self.subs))
        self.words, self.subs = [], []

    def _assign(self):
        """Remember NAME=literal (bash) or $NAME = literal (pwsh) when the statement is only that."""
        w = self.words
        if not w or len(self.vars) >= MAX_VARS:
            return
        name = value = None
        if self.pwsh:
            m = _PWSH_TARGET.match(w[0].text)
            if m and len(w) == 3 and w[1].text == "=":
                name, value, bad = m.group(1), w[2].text, w[2].dyn
            elif len(w) == 1 and _PWSH_ASSIGN.match(w[0].text):
                m = _PWSH_ASSIGN.match(w[0].text)
                name, value, bad = m.group(1), m.group(2), "$" in m.group(2)
        else:
            start = 1 if w[0].text in ("export", "declare", "local", "readonly", "typeset") else 0
            if len(w) == start + 1:
                m = _BASH_ASSIGN.match(w[start].text)
                if m:
                    name, value, bad = m.group(1), m.group(2), w[start].dyn
        if name is None:
            return
        if bad:
            self.vars.pop(name, None)
        else:
            self.vars[name] = value[:4096]

    def _newline(self):
        self._end()
        if self.pending:
            s, n = self.s, self.n
            for delim, tabs in self.pending:
                while self.i < n:
                    j = s.find("\n", self.i)
                    line = s[self.i:n if j < 0 else j].rstrip("\r")
                    self.i = n if j < 0 else j + 1
                    if (line.lstrip("\t") if tabs else line) == delim:
                        break
            self.pending = []

    def _command_position(self):
        return all(w.text in _PREFIX_KEEPS_VAR for w in self.words)

    # ---- the main loop ----------------------------------------------------------------------

    def run(self):
        s, n, pwsh = self.s, self.n, self.pwsh
        while self.i < n and self.budget[0] > 0:
            i = self.i
            c = s[i]
            if c in " \t\r":
                self.i = i + 1
            elif c == "\n":
                self.i = i + 1
                self._newline()
            elif c == "#":
                j = s.find("\n", i)
                self.i = n if j < 0 else j
            elif pwsh and c == "<" and s.startswith("<#", i):
                j = s.find("#>", i + 2)
                self.i = n if j < 0 else j + 2
            elif c == ";":
                self.i = i + 1
                self._end()
            elif c == "|" or (c == "&" and s[i + 1:i + 2] == "&"):
                self.i = i + (2 if s[i + 1:i + 2] == c else 1)
                self._end()
            elif c == "&" and s[i + 1:i + 2] != ">" and not pwsh:
                self.i = i + 1
                self._end()
            elif c == "&" and s[i + 1:i + 2] != ">" and not self.words:
                self.i = i + 1                      # pwsh call operator: the next word is the command
            elif c == ")" and self.sub and self.paren == 0:
                self.i = i + 1
                return
            elif c in "()" or (pwsh and c in "{}") or (
                    c in "{}" and s[i + 1:i + 2] in ("", " ", "\t", "\r", "\n", ";", "&", "|", "(", ")")):
                self.i = i + 1
                self.paren += c == "("
                self.paren -= c == ")" and self.paren > 0
                self._end()
            elif c in "<>&" or c.isdigit():
                m = _REDIR.match(s, i)
                if m:
                    self._redirect(m)
                else:
                    self._take()
            else:
                self._take()

    def _redirect(self, m):
        tok = m.group()
        self.i = m.end()
        if re.search(r"<<-?$", tok) and not tok.endswith("<<<") and not self.pwsh:
            self._skip_blank()
            d = self._word()
            if d is not None:
                self.pending.append((d.text, tok.endswith("-")))
        elif not re.search(r"&(?:\d+|-)$", tok):
            self._skip_blank()
            self._word()                           # the target: dropped

    def _skip_blank(self):
        s, n, i = self.s, self.n, self.i
        while i < n and s[i] in " \t":
            i += 1
        self.i = i

    def _take(self):
        start = self.i
        w = self._word()
        if self.i == start:                        # a lone '&' in pwsh, or anything unforeseen
            self.i = start + 1
            w = Word(self.s[start], False, True)
        if w is None:
            return
        self.budget[0] -= 1
        if w.whole is not None and self._command_position() and self.depth < MAX_DEPTH:
            value = self.vars.get(w.whole, "")
            self.budget[0] -= len(value) // 8
            inner = _Scanner(value, self.shell, self.budget, self.depth + 1)
            inner.run()
            inner._end()
            if inner.stmts:
                self.words.extend(inner.stmts[0].words)
                self.subs.extend(inner.stmts[0].subs)
                return
        self.words.append(w)

    # ---- one word ---------------------------------------------------------------------------

    def _word(self):
        s, n, pwsh = self.s, self.n, self.pwsh
        i = self.i
        buf = []
        dyn = quoted = False
        whole = None
        if pwsh and s.startswith(("@'", '@"'), i):
            m = _HERE_OPEN.match(s, i + 2)
            if m:
                close = s.find("\n" + s[i + 1] + "@", m.end() - 1)
                self.i = n if close < 0 else close + 3
                return Word("<here-string>", False, True)
        while i < n:
            m = self.plain.match(s, i)
            if m:
                buf.append(m.group())
                i = m.end()
                continue
            c = s[i]
            if c in " \t\r\n;&|()<>" or (pwsh and c in "{}"):
                break
            if c == "'":
                quoted = True
                i = self._single(i, buf)
            elif c == '"':
                quoted = True
                i, d = self._double(i, buf)
                dyn = dyn or d
            elif c == "$":
                before = len(buf)
                i, d, name = self._dollar(i, buf, False)
                dyn = dyn or d
                if name is not None and before == 0 and (i >= n or s[i] in " \t\r\n;&|()<>"):
                    whole = name
            elif c == "`" and pwsh:
                quoted = True
                i = self._escape(i, buf, "`")
            elif c == "`":
                i, d = self._backtick(i, buf)
                dyn = dyn or d
            elif c == "\\" and not pwsh:
                nxt = s[i + 1:i + 2]
                if nxt == "\r" and s[i + 2:i + 3] == "\n":
                    i += 3
                elif nxt and nxt in _BASH_ESCAPABLE:
                    if nxt != "\n":
                        buf.append(nxt)
                        quoted = True
                    i += 2
                else:
                    buf.append("\\")
                    i += 1
            else:                                   # '{' or '}' inside a bash word, and the like
                buf.append(c)
                i += 1
        self.i = i
        text = "".join(buf)
        if not text and not quoted and not dyn:
            return None
        return Word(text, dyn, quoted, whole)

    def _escape(self, i, buf, mark):
        nxt = self.s[i + 1:i + 2]
        if nxt == "\r" and self.s[i + 2:i + 3] == "\n":
            return i + 3
        if nxt != "\n" and nxt:
            buf.append(nxt)
        return i + 2

    def _single(self, i, buf):
        s, n = self.s, self.n
        i += 1
        while i < n:
            j = s.find("'", i)
            if j < 0:
                buf.append(s[i:])
                return n
            buf.append(s[i:j])
            if self.pwsh and s[j + 1:j + 2] == "'":
                buf.append("'")
                i = j + 2
                continue
            return j + 1
        return n

    def _double(self, i, buf):
        s, n, pwsh = self.s, self.n, self.pwsh
        i += 1
        dyn = False
        while i < n:
            m = self.dq.match(s, i)
            if m:
                buf.append(m.group())
                i = m.end()
                continue
            c = s[i]
            if c == '"':
                if pwsh and s[i + 1:i + 2] == '"':
                    buf.append('"')
                    i += 2
                    continue
                return i + 1, dyn
            if c == "$":
                i, d, _ = self._dollar(i, buf, True)
                dyn = dyn or d
            elif c == "`" and pwsh:
                i = self._escape(i, buf, "`")
            elif c == "`":
                i, d = self._backtick(i, buf)
                dyn = dyn or d
            else:                                   # a backslash in bash
                nxt = s[i + 1:i + 2]
                if nxt and nxt in '"\\$`':
                    buf.append(nxt)
                    i += 2
                elif nxt == "\n":
                    i += 2
                else:
                    buf.append("\\")
                    i += 1
        return n, dyn

    def _backtick(self, i, buf):
        j = self.s.find("`", i + 1)
        end = self.n if j < 0 else j
        if self.depth < MAX_DEPTH:
            self.subs.append(statements(self.s[i + 1:end], self.shell, self.budget, self.depth + 1))
        buf.append("`...`")
        return (self.n if j < 0 else j + 1), True

    def _match_paren(self, j):
        """Index of the ')' that closes a '(' already opened before j, else n."""
        s, n, depth, pos = self.s, self.n, 1, j
        while pos < n:
            m = _PAREN.search(s, pos)
            if not m:
                return n
            c = m.group()
            pos = m.end()
            if c == "(":
                depth += 1
            elif c == ")":
                depth -= 1
                if depth == 0:
                    return m.start()
            elif c == "\\":
                pos += 1
            else:
                k = s.find(c, pos)
                if k < 0:
                    return n
                pos = k + 1
        return n

    def _dollar(self, i, buf, in_dq):
        """Expand the '$' at s[i]. Returns (next index, dyn, name of a known variable or None)."""
        s, n = self.s, self.n
        nxt = s[i + 1:i + 2]
        if nxt == "(":
            buf.append("$(...)")
            if self.depth >= MAX_DEPTH:             # too deep to read: only find where it ends
                return min(self._match_paren(i + 2) + 1, n), True, None
            child = _Scanner(s, self.shell, self.budget, self.depth + 1, i + 2, True)
            child.run()
            child._end()
            self.subs.append(child.stmts)
            return child.i, True, None
        if nxt == "'" and not self.pwsh and not in_dq:
            j = i + 2
            while j < n and s[j] != "'":
                j += 2 if s[j] == "\\" else 1
            buf.append(s[i + 2:j])
            return min(j + 1, n), False, None
        if nxt == "{":
            j = s.find("}", i + 2)
            end = n if j < 0 else j
            name = s[i + 2:end]
            nxt_i = min(end + 1, n)
        else:
            m = self.var_re.match(s, i + 1)
            if not m:
                if nxt and nxt in "?@*#$!-0123456789":
                    buf.append("$" + nxt)
                    return i + 2, True, None
                buf.append("$")
                return i + 1, False, None
            name, nxt_i = m.group(), m.end()
        if self.pwsh and not self.words and not buf and _ASSIGN_AHEAD.match(s, nxt_i):
            buf.append(s[i:nxt_i])                  # the target of '$G = ...', not a use of $G
            return nxt_i, True, None
        if name in self.vars:
            buf.append(self.vars[name])
            return nxt_i, False, (None if in_dq else name)
        buf.append(s[i:nxt_i])
        return nxt_i, True, None


def statements(text, shell, budget=None, depth=0):
    """[Stmt, ...] for a command line. `budget` is a one-item list shared by nested calls."""
    sc = _Scanner(text or "", shell, budget if budget is not None else [MAX_UNITS], depth)
    sc.run()
    sc._end()
    return sc.stmts
