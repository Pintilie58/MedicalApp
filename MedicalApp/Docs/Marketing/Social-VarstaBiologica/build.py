import re, subprocess, pathlib
from PIL import Image
root = pathlib.Path(__file__).parent
svg = (root / "assets" / "qr-bio.svg").read_text()
svg = re.sub(r'width="\d+mm" height="\d+mm"', "", svg, count=1).replace("<path", '<path fill="#3A4A40"')
(root / "post.html").write_text((root / "template.html").read_text().replace("{{qr-bio}}", svg))
png = root / "MyMedicalApp_VarstaBiologica_1080.png"
subprocess.run(["google-chrome", "--headless=new", "--no-sandbox", "--disable-gpu", "--hide-scrollbars", "--window-size=1080,1080",
                "--virtual-time-budget=15000", f"--screenshot={png}", f"file://{root/'post.html'}"], check=True,
               stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
Image.open(png).convert("RGB").save(root / "MyMedicalApp_VarstaBiologica_1080.jpg", quality=92)
(root / "post.html").unlink()
print(Image.open(png).size)
