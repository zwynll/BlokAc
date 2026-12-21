# BlokAç

<img src="docs/screenshot.png" width="280" align="right" alt="BlokAç">

Claude, X, Facebook kimi saytlar bloklanıbsa, onları VPN-siz, Psiphon-suz açmaq üçün balaca proqram. Açırsan, yandırırsan, bitdi.

## Bu VPN-dir?

Yox. VPN trafikini başqa ölkədəki serverə göndərir, ona görə internet yavaşıyır. BlokAç heç yerə heç nə göndərmir, internetin elə öz internetindir. Sadəcə filtri aldadır.

Ona görə sürət dəyişmir. Yoxlamışam: adi internet ~60 Mbit/s, BlokAç ilə də ~60 Mbit/s. Psiphon ilə 0.2 Mbit/s idi 

## Necə işləyir?

Sayta girəndə kompüter ilk olaraq sayta "salam, claude.ai-yə gəlirəm" kimi bir paket göndərir. Bu paketdə saytın adı açıq yazılır. Şəbəkənin filtri o adı oxuyur, qadağan siyahısındadırsa bağlantını kəsir.

BlokAç bu paketi ortadan bölüb iki hissədə göndərir: `cla` və `ude.ai`. Filtr hər hissədə yarımçıq ad görür, tanımır və buraxır. Sayt isə hissələri birləşdirib normal oxuyur.

Bu qədər. Başqa heç nəyə toxunmur.

## Necə istifadə edim?

1. [Releases](../../releases)-dən `BlokAc.exe`-ni yüklə. Tək fayldır, başqa heç nə lazım deyil.
2. Psiphon və ya VPN açıqdırsa, bağla.
3. `BlokAc.exe`-ni aç. Özü yanır.
4. Brauzeri və Claude-u bağlayıb yenidən aç.

Böyük düymə ilə yandırıb söndürürsən.

- Yanılı ikən X bassan, tray-ə düşür və işləməyə davam edir. Tray ikonuna klik etsən, pəncərə yenə açılır.
- Sönülü ikən X bassan, proqram tam bağlanır.
- Qısa təlimat proqramın içindədir, "Təlimat"-a bas.

Windows "Windows protected your PC" yazsa, "More info", sonra "Run anyway" bas. Proqram imzalı olmadığı üçün belə deyir. Etibar etmirsənsə, aşağıda yazmışam ki özün necə yığasan.

## Nəyi açır, nəyi açmır?

**Açır:** adına görə bloklanan saytları. Bizdə yoxlamışam: Claude, X, Facebook, DeepSeek, Perplexity.

**Açmır:**
- IP ilə bloklanan saytları
- Oyunların özünü (oyun serverlərinə başqa yolla qoşulur, proxy-dən keçmir)
- Sayt özü ölkəni bloklayıbsa (BlokAç IP-ni dəyişmir)

Bir də: bəzi şəbəkələr bloklu sayta çox basanda interneti bir müddət kəsir. Sayt açılmırsa, təkrar-təkrar basma.

## Təhlükəsizdir?

- Admin icazəsi istəmir, drayver qurmur, antivirusu söndürmək lazım deyil.
- Yalnız sənin kompüterində işləyir (`127.0.0.1`), şəbəkədə başqası ona qoşula bilməz.
- Heç yerə heç nə göndərmir, heç nə yadda saxlamır.
- Şifrələmə dəyişmir. Parolların, mesajların əvvəlki kimi şifrəli gedir, BlokAç onları görə bilməz.
- Bütün kod bir fayldadır: [`src/BlokAc.cs`](src/BlokAc.cs). İstəyən baxa bilər.

Amma bil ki, adminlər hansı sayta getdiyini yenə də görə bilər. Bu, gizlənmək üçün proqram deyil, sadəcə bloku keçir.

## Psiphon da lazımdırsa

Psiphon-u da aça bilərsən. BlokAç yanılıdırsa, internet BlokAç-dan gedir. Söndürsən, Psiphon-a keçir.

## İnternet getdisə

Kompüter BlokAç açıq ikən birdən sönübsə, internet işləməyə bilər. BlokAç-ı bir də aç və Söndür bas, hər şey əvvəlki kimi olur.

## Özün yığmaq

Heç nə quraşdırmağa ehtiyac yoxdur, Windows-da lazım olan hər şey var. `src\build.bat`-ı aç, `BlokAc.exe` hazır olur.

## Əlavə

Bir gün işləməyi dayandırsa, başqa bölmə üsulunu sına:

```
BlokAc.exe --mode 2
BlokAc.exe --mode 3
```

Proqramı kənardan dayandırmaq üçün: `BlokAc.exe --off`

Fikri [zapret](https://github.com/bol-van/zapret) və [GoodbyeDPI](https://github.com/ValdikSS/GoodbyeDPI) kimi proqramlardan götürmüşəm, amma bu daha sadədir və drayver istəmir.

## Lisenziya

MIT. İstədiyin kimi istifadə et, dəyiş, paylaş.

by Zeynal
