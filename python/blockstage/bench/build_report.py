"""Inline bench/web/*.jpg into report_template.html -> report.html"""
import base64, os, re
H = os.path.dirname(os.path.abspath(__file__))
html = open(os.path.join(H, "report_template.html"), encoding="utf-8").read()
def uri(m):
    b = open(os.path.join(H, "web", m.group(1)), "rb").read()
    return 'src="data:image/jpeg;base64,' + base64.b64encode(b).decode() + '"'
open(os.path.join(H, "report.html"), "w", encoding="utf-8").write(re.sub(r'src="web/([\w.]+)"', uri, html))
print("wrote report.html")
