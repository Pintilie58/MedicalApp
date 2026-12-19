import re, subprocess, pathlib
from PIL import Image

root = pathlib.Path(__file__).parent
# (template, output name, A5 page names) or (template, output name, (width, height)) for social images
JOBS = [
    ("template_A5.html", "MyMedicalApp_Invita_si_Castiga_A5", ["pagina"]),
    ("template_patrat.html", "MyMedicalApp_Invita_si_Castiga_1080", (1080, 1080)),
]

def icon(m):
    name = m.group(1)
    svg = re.sub(r"<!--.*?-->", "", (root / "assets" / f"{name}.svg").read_text(), flags=re.S)
    if name.startswith("qr"):
        svg = re.sub(r"<\?xml.*?\?>", "", svg)
        svg = re.sub(r'width="\d+mm" height="\d+mm"', "", svg, count=1).replace("<path", '<path fill="#3A4A40"')
    return svg

chrome = ["google-chrome", "--headless=new", "--no-sandbox", "--disable-gpu", "--hide-scrollbars", "--virtual-time-budget=15000"]
for tpl, name, spec in JOBS:
    tmp = root / "_render.html"
    tmp.write_text(re.sub(r"\{\{([a-z0-9-]+)\}\}", icon, (root / tpl).read_text()))
    if isinstance(spec, tuple):
        png = root / f"{name}.png"
        subprocess.run(chrome + [f"--window-size={spec[0]},{spec[1]}", f"--screenshot={png}", f"file://{tmp}"], check=True,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        Image.open(png).convert("RGB").save(root / f"{name}.jpg", quality=92)
    else:
        pdf = root / f"{name}.pdf"
        subprocess.run(chrome + ["--no-pdf-header-footer", f"--print-to-pdf={pdf}", f"file://{tmp}"], check=True,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        subprocess.run(["pdftoppm", "-r", "300", "-png", str(pdf), str(root / "page")], check=True)
        pages = sorted(root.glob("page-*.png"))
        for side, src in zip(spec, pages):
            im = Image.open(src).convert("RGB")
            b = round(3 / 25.4 * 300)
            im = im.crop((b, b, im.width - b, im.height - b))
            base = name.replace("_A5", "")
            im.save(root / f"{base}_{side}_HD.png")
            im.resize((1240, round(1240 * im.height / im.width)), Image.LANCZOS).save(root / f"{base}_{side}_WhatsApp.png", optimize=True)
        for p in pages: p.unlink()
    tmp.unlink()
print(sorted(p.name for p in root.glob("*.p*g")) + sorted(p.name for p in root.glob("*.pdf")))
