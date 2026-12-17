# THIRD_PARTY_NOTICES.md から app/web/licenses.html を作る(権利表記を変えたら実行する)
# 使い方: python tools/gen-licenses.py
import html, pathlib
root = pathlib.Path(__file__).resolve().parent.parent
src = (root / "THIRD_PARTY_NOTICES.md").read_text(encoding="utf-8").splitlines()
out, table, inpre = [], [], False

def flush_table():
    global table
    if not table:
        return
    rows = [r.strip("|").split("|") for r in table if not set(r.replace("|", "").strip()) <= set("-")]
    cells = lambda r, t: "".join(f"<{t}>{html.escape(c.strip())}</{t}>" for c in r)
    out.append("<table>" + "".join(f"<tr>{cells(r, 'th' if i == 0 else 'td')}</tr>" for i, r in enumerate(rows)) + "</table>")
    table = []

for line in src:
    if line.startswith("```"):
        out.append("</pre>" if inpre else "<pre>")
        inpre = not inpre
        continue
    if inpre:
        out.append(html.escape(line))
        continue
    if line.startswith("|"):
        table.append(line)
        continue
    flush_table()
    if line.startswith("# ") or line.strip() in ("", "---"):
        continue
    out.append(f"<h2>{html.escape(line[3:])}</h2>" if line.startswith("## ") else f"<p>{html.escape(line)}</p>")
flush_table()
body = "\n".join(out).replace("<pre>\n", "<pre>").replace("\n</pre>", "</pre>")
page = f"""<!DOCTYPE html>
<html lang="ja">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>ライセンス - Sync Overlay（仮）</title>
<link rel="stylesheet" href="legal.css">
</head>
<body>
<main>
<h1>ライセンス</h1>
<p class="meta">Sync Overlay（仮）が使っているソフトウェアと素材の権利表記</p>
{body}
<nav><a href="terms.html">利用規約</a><a href="privacy.html">プライバシーポリシー</a></nav>
</main>
</body>
</html>
"""
(root / "app" / "web" / "licenses.html").write_text(page, encoding="utf-8")
print("licenses.html written")
