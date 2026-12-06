// language: C++ (Arduino), file: deck.ino
// board: ESP32-2432S028 (CYD 2.8" ILI9341_2 320x240 + XPT2046 Touch)
//   TFT: CS 15, MOSI 13, SCLK 14, MISO 12, DC 2, RST -1, BL 21
//   Touch: XPT2046 on VSPI: CS 33, IRQ 36, MOSI 32, MISO 39, CLK 25
//
// Features:
//   - App buttons: display real 32x32 ARGB4444 application icons extracted from Windows .exe/.lnk
//   - Non-app buttons (Copy, Paste, Vol+, Vol-, Mute, Media, etc.): display clean bare vector icons
//     directly on the button surface (NO circle/badge behind the icon)
//   - Customizable Grid Rows (1..4) x Columns (2..5) and Label Lines

#include <SPI.h>
#include <TFT_eSPI.h>
#include <XPT2046_Touchscreen.h>
#include <Preferences.h>
#include <string.h>
#include <ctype.h>

#define XPT2046_IRQ  36
#define XPT2046_MOSI 32
#define XPT2046_MISO 39
#define XPT2046_CLK  25
#define XPT2046_CS   33
#define PIN_TFT_BL   21

#define ROT_TFT   1
#define ROT_TOUCH 1

#define MAX_BTNS 20
#define ICON_W   32
#define ICON_H   32
#define ICON_PIX (ICON_W * ICON_H)

#define DEF_RX0 200
#define DEF_RY0 240
#define DEF_RX1 3700
#define DEF_RY1 3800

TFT_eSPI tft = TFT_eSPI();
SPIClass touchSPI = SPIClass(VSPI);
XPT2046_Touchscreen ts(XPT2046_CS, XPT2046_IRQ);
Preferences nvs;

struct Btn {
  char label[25];
  uint8_t r, g, b;
  bool hasIcon;
  uint8_t vecType; // 0:none, 2:copy, 3:paste, 4:vol+, 5:vol-, 6:mute, 7:play, 8:hotkey, 9:next, 10:prev, 11:web
};

static Btn btns[MAX_BTNS];
static uint16_t iconPool[MAX_BTNS][ICON_PIX];

static uint8_t gridRows = 2;   // 1..4
static uint8_t gridCols = 4;   // 2..5
static uint8_t uiStyle  = 0;   // 0: Dark Minimal, 1: Solid Flat
static uint8_t textMode = 0;   // 0: Icon + 1 line, 1: Icon + 2 lines, 2: Icon only, 3: Text only
static uint8_t brightness = 100; // 5..100 (%)
static bool swapRB  = false;
static bool invDisp = true;
static bool flip180 = false;
static uint8_t displayMode = 0; // 0: Deck, 1: PC Monitor
static uint8_t monStyle = 0;    // 0: AIDA64 Rings, 1: Cyberpunk HUD, 2: Big Clock, 3: Minimal Cards
static int lastMonMask = -1;
static int lastMonStyle = -1;

struct MonData {
  int mask;
  char timeStr[16];
  char dateStr[16];
  int cpu;
  int ram;
  char ramTxt[20];
  int gpu;
  int gpuTemp;
  char netDown[16];
  char netUp[16];
  int disk;
};
static MonData mon = { 31, "--:--:--", "--/--", 0, 0, "0/0G", 0, 0, "0K", "0K", 0 };
static uint8_t cpuHist[28];
static uint8_t gpuHist[28];
static uint8_t histCount = 0;

static int calBounds[4] = { DEF_RX0, DEF_RY0, DEF_RX1, DEF_RY1 };
static bool needRender = true;
static String serBuf;

static int activeBtn = -1;
static unsigned long pressStartMs = 0;
static unsigned long lastReleaseMs = 0;
static bool holdCalTriggered = false;

static void calibrateTouch();

static void setBacklight(int pct, bool saveToNvs) {
  if (pct < 5) pct = 5;
  if (pct > 100) pct = 100;
  brightness = (uint8_t)pct;
  int pwm = (pct * 255) / 100;
  analogWrite(PIN_TFT_BL, pwm);
  if (saveToNvs) {
    nvs.putUChar("bri", brightness);
  }
}

// ------------------------------------------------------------------ Color Helpers
static uint16_t rgb(uint8_t r, uint8_t g, uint8_t b) {
  if (swapRB) {
    return tft.color565(b, g, r);
  }
  return tft.color565(r, g, b);
}

static void blendRgbVals(uint8_t r1, uint8_t g1, uint8_t b1,
                         uint8_t r2, uint8_t g2, uint8_t b2,
                         uint8_t alpha255,
                         uint8_t& outR, uint8_t& outG, uint8_t& outB) {
  uint16_t inv = 255 - alpha255;
  outR = (uint8_t)((r1 * inv + r2 * alpha255) / 255);
  outG = (uint8_t)((g1 * inv + g2 * alpha255) / 255);
  outB = (uint8_t)((b1 * inv + b2 * alpha255) / 255);
}

static uint16_t blendRgb(uint8_t r1, uint8_t g1, uint8_t b1, uint8_t r2, uint8_t g2, uint8_t b2, uint8_t alpha255) {
  uint8_t r, g, b;
  blendRgbVals(r1, g1, b1, r2, g2, b2, alpha255, r, g, b);
  return rgb(r, g, b);
}

static void parseHexRgb(const char* hex, uint8_t& r, uint8_t& g, uint8_t& b) {
  int ir = 59, ig = 130, ib = 246;
  if (hex) {
    if (hex[0] == '#') hex++;
    if (strlen(hex) >= 6) {
      sscanf(hex, "%2x%2x%2x", &ir, &ig, &ib);
    }
  }
  r = (uint8_t)ir;
  g = (uint8_t)ig;
  b = (uint8_t)ib;
}

static bool strContainsCI(const char* haystack, const char* needle) {
  if (!haystack || !needle) return false;
  size_t nlen = strlen(needle);
  if (nlen == 0) return false;
  for (const char* p = haystack; *p; p++) {
    size_t i = 0;
    while (i < nlen && p[i] && tolower((unsigned char)p[i]) == tolower((unsigned char)needle[i])) {
      i++;
    }
    if (i == nlen) return true;
  }
  return false;
}

static uint8_t inferVectorIcon(const char* label) {
  if (!label || !label[0]) return 0;
  if (strContainsCI(label, "vol+") || strContainsCI(label, "up")) return 4;
  if (strContainsCI(label, "vol-") || strContainsCI(label, "down")) return 5;
  if (strContainsCI(label, "mute")) return 6;
  if (strContainsCI(label, "copy")) return 2;
  if (strContainsCI(label, "paste")) return 3;
  if (strContainsCI(label, "play") || strContainsCI(label, "media") || strContainsCI(label, "music")) return 7;
  if (strContainsCI(label, "next")) return 9;
  if (strContainsCI(label, "prev")) return 10;
  if (strContainsCI(label, "web") || strContainsCI(label, "url")) return 11;
  return 0;
}

// ------------------------------------------------------------------ Bare Vector Icons (NO circle/box behind!)
static void drawBareVectorIcon(int cx, int cy, uint8_t type, uint16_t fg, uint16_t cardBg) {
  switch (type) {
    case 2: // Copy (two overlapping document pages, larger & clean)
      tft.drawRoundRect(cx - 10, cy - 11, 14, 17, 2, fg);
      tft.drawRoundRect(cx - 9,  cy - 10, 12, 15, 2, fg);
      tft.fillRoundRect(cx - 4,  cy - 6,  14, 17, 2, cardBg);
      tft.drawRoundRect(cx - 4,  cy - 6,  14, 17, 2, fg);
      tft.drawRoundRect(cx - 3,  cy - 5,  12, 15, 2, fg);
      tft.fillRect(cx - 1, cy - 1, 8, 2, fg);
      tft.fillRect(cx - 1, cy + 3, 8, 2, fg);
      tft.fillRect(cx - 1, cy + 7, 5, 2, fg);
      break;

    case 3: // Paste (clipboard, larger & clean)
      tft.drawRoundRect(cx - 9, cy - 9, 18, 21, 3, fg);
      tft.drawRoundRect(cx - 8, cy - 8, 16, 19, 2, fg);
      tft.fillRoundRect(cx - 5, cy - 12, 10, 5, 2, fg);
      tft.fillRect(cx - 5, cy - 2, 10, 2, fg);
      tft.fillRect(cx - 5, cy + 2, 10, 2, fg);
      tft.fillRect(cx - 5, cy + 6, 7,  2, fg);
      break;

    case 4: // Vol+ (speaker + bold plus, no background circle)
      tft.fillRect(cx - 12, cy - 4, 5, 9, fg);
      tft.fillTriangle(cx - 7, cy - 4, cx - 1, cy - 10, cx - 1, cy + 10, fg);
      tft.fillTriangle(cx - 7, cy - 4, cx - 7, cy + 4,  cx - 1, cy + 10, fg);
      tft.fillRect(cx + 3, cy - 1, 9, 3, fg);
      tft.fillRect(cx + 6, cy - 4, 3, 9, fg);
      break;

    case 5: // Vol- (speaker + bold minus, no background circle)
      tft.fillRect(cx - 12, cy - 4, 5, 9, fg);
      tft.fillTriangle(cx - 7, cy - 4, cx - 1, cy - 10, cx - 1, cy + 10, fg);
      tft.fillTriangle(cx - 7, cy - 4, cx - 7, cy + 4,  cx - 1, cy + 10, fg);
      tft.fillRect(cx + 3, cy - 1, 9, 3, fg);
      break;

    case 6: // Mute (speaker + bold X)
      tft.fillRect(cx - 12, cy - 4, 5, 9, fg);
      tft.fillTriangle(cx - 7, cy - 4, cx - 1, cy - 10, cx - 1, cy + 10, fg);
      tft.fillTriangle(cx - 7, cy - 4, cx - 7, cy + 4,  cx - 1, cy + 10, fg);
      tft.drawLine(cx + 3, cy - 5, cx + 11, cy + 5, fg);
      tft.drawLine(cx + 4, cy - 5, cx + 11, cy + 4, fg);
      tft.drawLine(cx + 11, cy - 5, cx + 3, cy + 5, fg);
      tft.drawLine(cx + 10, cy - 5, cx + 3, cy + 4, fg);
      break;

    case 7: // Media Play/Pause
      tft.fillTriangle(cx - 9, cy - 9, cx - 9, cy + 9, cx + 4, cy, fg);
      tft.fillRect(cx + 7, cy - 8, 3, 17, fg);
      break;

    case 8: // Hotkey (lightning / shortcut)
      tft.fillTriangle(cx + 2, cy - 11, cx - 7, cy + 1, cx, cy + 1, fg);
      tft.fillTriangle(cx - 2, cy + 11, cx + 7, cy - 1, cx, cy - 1, fg);
      break;

    case 9: // Media Next
      tft.fillTriangle(cx - 9, cy - 8, cx - 9, cy + 8, cx + 3, cy, fg);
      tft.fillRect(cx + 5, cy - 8, 4, 17, fg);
      break;

    case 10: // Media Prev
      tft.fillTriangle(cx + 9, cy - 8, cx + 9, cy + 8, cx - 3, cy, fg);
      tft.fillRect(cx - 9, cy - 8, 4, 17, fg);
      break;

    case 11: // Globe / URL
      tft.drawCircle(cx, cy, 10, fg);
      tft.drawCircle(cx, cy, 9, fg);
      tft.fillRect(cx - 9, cy, 19, 2, fg);
      tft.fillRect(cx, cy - 9, 2, 19, fg);
      tft.drawCircle(cx, cy, 5, fg);
      break;
  }
}

// ------------------------------------------------------------------ Base64 Decoder for ARGB4444 App Icons
static int b64Val(char c) {
  if (c >= 'A' && c <= 'Z') return c - 'A';
  if (c >= 'a' && c <= 'z') return c - 'a' + 26;
  if (c >= '0' && c <= '9') return c - '0' + 52;
  if (c == '+') return 62;
  if (c == '/') return 63;
  return -1;
}

static bool decodeIconB64(const char* b64, uint16_t* dst) {
  uint8_t* out = (uint8_t*)dst;
  const int targetBytes = ICON_PIX * 2;
  int outIdx = 0;
  uint32_t acc = 0;
  int bits = 0;

  for (const char* p = b64; *p && outIdx < targetBytes; p++) {
    int v = b64Val(*p);
    if (v < 0) continue;
    acc = (acc << 6) | (uint32_t)v;
    bits += 6;
    if (bits >= 8) {
      bits -= 8;
      out[outIdx++] = (uint8_t)((acc >> bits) & 0xFF);
    }
  }
  return outIdx == targetBytes;
}

static void drawAppIcon(int idx, int drawX, int drawY, int targetSize, uint8_t bgR, uint8_t bgG, uint8_t bgB) {
  if (idx < 0 || idx >= MAX_BTNS || !btns[idx].hasIcon) return;
  const uint16_t* src = iconPool[idx];
  uint16_t line[32];

  for (int y = 0; y < targetSize; y++) {
    int sy = (targetSize == 32) ? y : (y * 32 / targetSize);
    for (int x = 0; x < targetSize; x++) {
      int sx = (targetSize == 32) ? x : (x * 32 / targetSize);
      uint16_t px = src[sy * 32 + sx];
      uint8_t a4 = (px >> 12) & 0x0F;
      if (a4 == 0) {
        line[x] = rgb(bgR, bgG, bgB);
      } else {
        uint8_t r = ((px >> 8) & 0x0F) * 17;
        uint8_t g = ((px >> 4) & 0x0F) * 17;
        uint8_t b = (px & 0x0F) * 17;
        if (a4 == 15) {
          line[x] = rgb(r, g, b);
        } else {
          uint8_t alpha = a4 * 17;
          line[x] = blendRgb(bgR, bgG, bgB, r, g, b, alpha);
        }
      }
    }
    tft.pushImage(drawX, drawY + y, targetSize, 1, line);
  }
}

// ------------------------------------------------------------------ Text Splitting & Bold Drawing
static void splitTwoLines(const char* txt, char* line1, size_t max1, char* line2, size_t max2) {
  line1[0] = 0;
  line2[0] = 0;
  if (!txt || !txt[0]) return;

  size_t len = strlen(txt);
  int bestSplit = -1;
  int mid = (int)len / 2;
  for (int i = 0; i < (int)len; i++) {
    if (txt[i] == ' ') {
      if (bestSplit == -1 || abs(i - mid) < abs(bestSplit - mid)) {
        bestSplit = i;
      }
    }
  }

  if (bestSplit > 0) {
    size_t l1 = (size_t)bestSplit;
    if (l1 >= max1) l1 = max1 - 1;
    memcpy(line1, txt, l1);
    line1[l1] = 0;

    const char* p2 = txt + bestSplit + 1;
    strncpy(line2, p2, max2 - 1);
    line2[max2 - 1] = 0;
  } else if (len > 9) {
    size_t l1 = len / 2;
    if (l1 >= max1) l1 = max1 - 1;
    memcpy(line1, txt, l1);
    line1[l1] = 0;
    strncpy(line2, txt + l1, max2 - 1);
    line2[max2 - 1] = 0;
  } else {
    strncpy(line1, txt, max1 - 1);
    line1[max1 - 1] = 0;
  }
}

static void drawBoldLine(const char* txt, int cx, int cy, int maxW, bool allowLargeFont, uint16_t fg) {
  if (!txt || !txt[0]) return;
  tft.setTextColor(fg);
  tft.setTextSize(1);

#ifdef LOAD_GFXFF
  if (allowLargeFont) {
    tft.setFreeFont(&FreeSansBold9pt7b);
    if (tft.textWidth(txt) <= maxW) {
      tft.setTextDatum(MC_DATUM);
      tft.drawString(txt, cx, cy - 1);
      tft.setTextFont(2);
      tft.setTextDatum(TL_DATUM);
      return;
    }
    tft.setTextFont(2);
  }
#endif

  tft.setTextDatum(MC_DATUM);
  tft.drawString(txt, cx, cy, 2);
  tft.drawString(txt, cx + 1, cy, 2);
  tft.setTextDatum(TL_DATUM);
}

static void drawButtonVisualIcon(int i, int cx, int topY, int icoSz, uint8_t bgR, uint8_t bgG, uint8_t bgB, uint16_t vecCol) {
  if (btns[i].hasIcon) {
    drawAppIcon(i, cx - icoSz / 2, topY, icoSz, bgR, bgG, bgB);
  } else if (btns[i].vecType != 0) {
    drawBareVectorIcon(cx, topY + icoSz / 2, btns[i].vecType, vecCol, rgb(bgR, bgG, bgB));
  }
}

static void drawButton(int i, bool pressed) {
  int total = gridRows * gridCols;
  if (i < 0 || i >= total || i >= MAX_BTNS) return;

  int cellW = 320 / gridCols;
  int cellH = 240 / gridRows;
  int pad   = (gridRows >= 4 || gridCols >= 5) ? 3 : 4;
  int x     = (i % gridCols) * cellW + pad;
  int y     = (i / gridCols) * cellH + pad;
  int cardW = cellW - pad * 2;
  int cardH = cellH - pad * 2;
  int rad   = (cardH < 65) ? 7 : 10;

  uint8_t ar = btns[i].r, ag = btns[i].g, ab = btns[i].b;
  uint16_t accent = rgb(ar, ag, ab);
  uint16_t white  = rgb(255, 255, 255);

  uint8_t bgR, bgG, bgB;
  if (uiStyle == 1) {
    if (pressed) {
      blendRgbVals(0, 0, 0, ar, ag, ab, 150, bgR, bgG, bgB);
    } else {
      bgR = ar; bgG = ag; bgB = ab;
    }
    uint16_t fill = rgb(bgR, bgG, bgB);
    uint16_t border = pressed ? white : blendRgb(255, 255, 255, ar, ag, ab, 190);
    tft.fillRoundRect(x, y, cardW, cardH, rad, fill);
    tft.drawRoundRect(x, y, cardW, cardH, rad, border);
  } else {
    if (pressed) {
      blendRgbVals(18, 20, 26, ar, ag, ab, 170, bgR, bgG, bgB);
    } else {
      blendRgbVals(15, 17, 23, ar, ag, ab, 20, bgR, bgG, bgB);
    }
    uint16_t fill = rgb(bgR, bgG, bgB);
    uint16_t border = pressed ? white : accent;
    tft.fillRoundRect(x, y, cardW, cardH, rad, fill);
    tft.drawRoundRect(x, y, cardW, cardH, rad, border);
    if (cardH >= 64) {
      uint16_t barCol = pressed ? white : accent;
      tft.fillRoundRect(x + cardW / 4, y + cardH - 8, cardW / 2, 3, 1, barCol);
    }
  }

  // Vector icon color: in Dark Minimal style uses bright white or accent, in Solid Flat uses pure white
  uint16_t vecCol = (uiStyle == 0 && !pressed) ? accent : white;

  const char* txt = btns[i].label;
  bool hasAnyIcon = btns[i].hasIcon || (btns[i].vecType != 0);
  bool showIcon = (textMode != 3) && hasAnyIcon;
  bool showText = (textMode != 2) && (txt[0] != 0);
  bool twoLines = (textMode == 1) || (textMode == 3 && strlen(txt) > 9);

  int cx = x + cardW / 2;
  int cy = y + cardH / 2;

  if (showIcon && !showText) {
    int icoSz = (cardH < 44) ? 24 : 32;
    drawButtonVisualIcon(i, cx, cy - icoSz / 2, icoSz, bgR, bgG, bgB, vecCol);
    return;
  }

  if (!showIcon && showText) {
    if (twoLines) {
      char l1[16], l2[16];
      splitTwoLines(txt, l1, sizeof(l1), l2, sizeof(l2));
      if (l2[0]) {
        drawBoldLine(l1, cx, cy - 10, cardW - 8, cardH >= 85, white);
        drawBoldLine(l2, cx, cy + 10, cardW - 8, cardH >= 85, white);
      } else {
        drawBoldLine(l1, cx, cy, cardW - 8, true, white);
      }
    } else {
      drawBoldLine(txt, cx, cy, cardW - 8, true, white);
    }
    return;
  }

  if (showIcon && showText) {
    int icoSz = (cardH < 64) ? 24 : 32;
    if (twoLines && cardH >= 74) {
      char l1[16], l2[16];
      splitTwoLines(txt, l1, sizeof(l1), l2, sizeof(l2));
      if (l2[0]) {
        int topPad = (cardH - (icoSz + 34)) / 2;
        if (topPad < 4) topPad = 4;
        drawButtonVisualIcon(i, cx, y + topPad, icoSz, bgR, bgG, bgB, vecCol);
        drawBoldLine(l1, cx, y + topPad + icoSz + 10, cardW - 6, false, white);
        drawBoldLine(l2, cx, y + topPad + icoSz + 26, cardW - 6, false, white);
        return;
      }
    }

    int blockH = icoSz + 18;
    int topY = y + (cardH - blockH) / 2 - 1;
    if (topY < y + 4) topY = y + 4;
    drawButtonVisualIcon(i, cx, topY, icoSz, bgR, bgG, bgB, vecCol);
    drawBoldLine(txt, cx, topY + icoSz + 11, cardW - 6, cardH >= 95, white);
  }
}

static uint16_t gaugeColor(int pct) {
  if (pct >= 85) return rgb(239, 68, 68);
  if (pct >= 60) return rgb(245, 158, 11);
  return rgb(34, 197, 94);
}

static void drawMonBarCard(int x, int y, int w, int h, const char* title, const char* valStr, int pct, uint16_t barCol, bool full) {
  uint16_t cardBg = rgb(18, 22, 31);
  uint16_t border = rgb(40, 48, 66);
  if (full) {
    tft.fillRoundRect(x, y, w, h, 8, cardBg);
    tft.drawRoundRect(x, y, w, h, 8, border);
    tft.setTextColor(rgb(148, 163, 184), cardBg);
    tft.setTextDatum(TL_DATUM);
    tft.drawString(title, x + 10, y + 6, 2);
  }
  // Value text (top-right)
  tft.fillRect(x + w / 2 - 10, y + 5, w / 2 + 2, 18, cardBg);
  tft.setTextColor(rgb(245, 248, 255), cardBg);
  tft.setTextDatum(TR_DATUM);
  tft.drawString(valStr, x + w - 10, y + 6, 2);
  tft.setTextDatum(TL_DATUM);

  // Progress bar
  int bx = x + 10, by = y + h - 14, bw = w - 20, bh = 7;
  if (pct < 0) pct = 0; if (pct > 100) pct = 100;
  int fillW = (bw * pct) / 100;
  tft.fillRoundRect(bx, by, bw, bh, 3, rgb(30, 36, 50));
  if (fillW > 2) tft.fillRoundRect(bx, by, fillW, bh, 3, barCol);
}

static void drawArcGauge270(int cx, int cy, int r, int thick, int pct, uint16_t fgCol, uint16_t bgCol, bool withZoneRing, const char* title, const char* valStr, const char* unitStr) {
  if (pct < 0) pct = 0; if (pct > 100) pct = 100;
  uint16_t trackCol = rgb(48, 60, 72);
  tft.drawSmoothArc(cx, cy, r, r - thick, 45, 315, trackCol, bgCol, false);
  if (pct > 0) {
    uint32_t endA = 45 + (uint32_t)(pct * 270) / 100;
    if (endA > 46) tft.drawSmoothArc(cx, cy, r, r - thick, 45, endA, fgCol, bgCol, false);
  }
  if (withZoneRing) {
    int zr = r + 4;
    tft.drawSmoothArc(cx, cy, zr, zr - 2, 45, 210, rgb(0, 230, 80), bgCol, false);
    tft.drawSmoothArc(cx, cy, zr, zr - 2, 212, 265, rgb(250, 210, 0), bgCol, false);
    tft.drawSmoothArc(cx, cy, zr, zr - 2, 267, 315, rgb(245, 35, 35), bgCol, false);
  }
  // Clear center text area
  tft.fillCircle(cx, cy, r - thick - 2, bgCol);
  tft.setTextDatum(MC_DATUM);
  tft.setTextColor(rgb(210, 220, 235), bgCol);
  tft.drawString(title, cx, cy - 18, 1);
  tft.setTextColor(fgCol, bgCol);
  tft.drawString(valStr, cx, cy + 1, 4);
  tft.setTextColor(rgb(180, 195, 210), bgCol);
  tft.drawString(unitStr, cx, cy + 19, 1);
  tft.setTextDatum(TL_DATUM);
}

static void drawRingGauge360(int cx, int cy, int r, int thick, int pct, uint16_t fgCol, uint16_t bgCol, const char* title, const char* valStr, const char* unitStr) {
  if (pct < 0) pct = 0; if (pct > 100) pct = 100;
  uint16_t trackCol = rgb(52, 64, 76);
  tft.drawSmoothArc(cx, cy, r, r - thick, 0, 360, trackCol, bgCol, false);
  if (pct > 0) {
    uint32_t span = (uint32_t)(pct * 360) / 100;
    if (span <= 180) {
      tft.drawSmoothArc(cx, cy, r, r - thick, 180, 180 + span, fgCol, bgCol, false);
    } else {
      tft.drawSmoothArc(cx, cy, r, r - thick, 180, 360, fgCol, bgCol, false);
      tft.drawSmoothArc(cx, cy, r, r - thick, 0, span - 180, fgCol, bgCol, false);
    }
  }
  tft.fillCircle(cx, cy, r - thick - 2, bgCol);
  tft.setTextDatum(MC_DATUM);
  tft.setTextColor(rgb(120, 230, 140), bgCol);
  tft.drawString(title, cx, cy - 18, 1);
  tft.setTextColor(fgCol, bgCol);
  tft.drawString(valStr, cx, cy + 1, 4);
  tft.setTextColor(rgb(180, 220, 140), bgCol);
  tft.drawString(unitStr, cx, cy + 19, 1);
  tft.setTextDatum(TL_DATUM);
}

static void drawSparkline(int x, int y, int w, int h, const uint8_t* data, uint8_t cnt, int minV, int maxV, uint16_t lineCol, uint16_t bgCol) {
  tft.fillRect(x, y, w, h, bgCol);
  if (cnt < 2) return;
  int range = maxV - minV;
  if (range < 1) range = 1;
  for (int i = 1; i < cnt; i++) {
    int x0 = x + ((i - 1) * (w - 2)) / 27;
    int x1 = x + (i * (w - 2)) / 27;
    int v0 = data[i - 1]; if (v0 < minV) v0 = minV; if (v0 > maxV) v0 = maxV;
    int v1 = data[i];     if (v1 < minV) v1 = minV; if (v1 > maxV) v1 = maxV;
    int y0 = y + h - 2 - ((v0 - minV) * (h - 4)) / range;
    int y1 = y + h - 2 - ((v1 - minV) * (h - 4)) / range;
    tft.drawLine(x0, y0, x1, y1, lineCol);
  }
}

// Style 0: AIDA64 Circular Rings + Live Sparkline Graphs (Pure Black)
static void renderMonAida64(bool full) {
  uint16_t bg = rgb(0, 0, 0);
  uint16_t cyan = rgb(0, 240, 255);
  uint16_t neonGreen = rgb(0, 245, 70);
  uint16_t neonYellow = rgb(250, 225, 0);
  if (full) {
    tft.fillScreen(bg);
    tft.setTextColor(rgb(150, 165, 185), bg);
    tft.drawString("AIDA MONITOR", 6, 4, 1);
    tft.fillRoundRect(262, 2, 54, 16, 4, rgb(25, 30, 42));
    tft.setTextColor(rgb(220, 230, 245), rgb(25, 30, 42));
    tft.setTextDatum(MC_DATUM);
    tft.drawString("DECK >", 289, 10, 1);
    tft.setTextDatum(TL_DATUM);

    tft.setTextColor(rgb(230, 235, 245), bg);
    tft.drawString("LOAD - %", 214, 24, 1);
    tft.drawString("GPU Usage", 232, 92, 2);
    tft.drawString("GPU TEMP - C", 214, 142, 1);
  }

  // Top-Left: CPU Ring (with outer green/yellow/red zone arc)
  char cpuS[8]; snprintf(cpuS, sizeof(cpuS), "%d", mon.cpu);
  drawArcGauge270(56, 74, 44, 9, mon.cpu, neonGreen, bg, true, "CPU LOAD", cpuS, "%");

  // Top-Center: RAM Ring (full 360 cyan ring)
  char ramS[8]; snprintf(ramS, sizeof(ramS), "%d", mon.ram);
  drawRingGauge360(158, 74, 44, 10, mon.ram, cyan, bg, "RAM USAGE", ramS, mon.ramTxt);

  // Bottom-Left: Storage / Disk Ring
  char dskS[8]; snprintf(dskS, sizeof(dskS), "%d", mon.disk);
  drawArcGauge270(56, 184, 38, 8, mon.disk, neonYellow, bg, true, "STORAGE", dskS, "%");

  // Bottom-Center: Clock Ring / Digital Readout
  tft.fillRect(110, 148, 96, 76, bg);
  tft.setTextDatum(MC_DATUM);
  tft.setTextColor(rgb(140, 160, 180), bg);
  tft.drawString("CLOCK", 158, 158, 1);
  tft.setTextColor(cyan, bg);
  tft.drawString(mon.timeStr, 158, 182, 4);
  tft.setTextColor(rgb(180, 195, 210), bg);
  tft.drawString(mon.dateStr, 158, 206, 2);
  tft.setTextDatum(TL_DATUM);

  // Top-Right: CPU LOAD Sparkline
  tft.fillRect(280, 20, 36, 14, bg);
  tft.setTextDatum(TR_DATUM);
  tft.setTextColor(rgb(255, 255, 255), bg);
  tft.drawString(cpuS, 314, 21, 2);
  tft.setTextDatum(TL_DATUM);
  drawSparkline(214, 38, 100, 44, cpuHist, histCount, 0, 100, rgb(45, 160, 220), bg);

  // Mid-Right: GPU Usage Cyan Bar
  int gbw = 100, gbh = 16;
  tft.fillRect(214, 114, gbw, gbh, rgb(55, 75, 85));
  int gfill = (gbw * constrain(mon.gpu, 0, 100)) / 100;
  if (gfill > 0) tft.fillRect(214, 114, gfill, gbh, cyan);

  // Bottom-Right: GPU TEMP Sparkline
  char gtS[8];
  if (mon.gpuTemp > 0) snprintf(gtS, sizeof(gtS), "%dC", mon.gpuTemp);
  else snprintf(gtS, sizeof(gtS), "%d%%", mon.gpu);
  tft.fillRect(280, 138, 36, 14, bg);
  tft.setTextDatum(TR_DATUM);
  tft.setTextColor(rgb(255, 255, 255), bg);
  tft.drawString(gtS, 314, 139, 2);
  tft.setTextDatum(TL_DATUM);
  drawSparkline(214, 156, 100, 52, gpuHist, histCount, 25, 95, rgb(45, 160, 220), bg);

  // Bottom Net footer
  tft.fillRect(214, 214, 102, 18, bg);
  tft.setTextColor(rgb(120, 140, 160), bg);
  char nf[28]; snprintf(nf, sizeof(nf), "D:%s U:%s", mon.netDown, mon.netUp);
  tft.drawString(nf, 214, 218, 1);
}

// Style 1: Cyberpunk Neon HUD
static void renderMonCyber(bool full) {
  uint16_t bg = rgb(6, 8, 16);
  uint16_t neonPink = rgb(236, 72, 153);
  uint16_t neonCyan = rgb(34, 211, 238);
  uint16_t neonPurp = rgb(168, 85, 247);
  if (full) {
    tft.fillScreen(bg);
    tft.drawRect(4, 4, 312, 232, rgb(35, 42, 70));
    tft.drawLine(4, 30, 316, 30, neonPurp);
    tft.setTextColor(neonCyan, bg);
    tft.drawString("CYBER // HUD", 12, 9, 2);
    tft.fillRoundRect(250, 7, 60, 20, 4, rgb(40, 20, 60));
    tft.drawRoundRect(250, 7, 60, 20, 4, neonPink);
    tft.setTextDatum(MC_DATUM);
    tft.setTextColor(rgb(255, 255, 255), rgb(40, 20, 60));
    tft.drawString("DECK >", 280, 17, 1);
    tft.setTextDatum(TL_DATUM);
  }

  // Clock Banner
  tft.fillRect(12, 36, 296, 36, bg);
  tft.setTextColor(rgb(255, 255, 255), bg);
  tft.drawString(mon.timeStr, 14, 40, 4);
  tft.setTextDatum(TR_DATUM);
  tft.setTextColor(neonPink, bg);
  tft.drawString(mon.dateStr, 306, 46, 2);
  tft.setTextDatum(TL_DATUM);

  // 3 Neon Rings (CPU, RAM, GPU)
  char cS[8], rS[8], gS[8], gtU[8];
  snprintf(cS, sizeof(cS), "%d", mon.cpu);
  snprintf(rS, sizeof(rS), "%d", mon.ram);
  snprintf(gS, sizeof(gS), "%d", mon.gpu);
  if (mon.gpuTemp > 0) snprintf(gtU, sizeof(gtU), "%dC", mon.gpuTemp);
  else snprintf(gtU, sizeof(gtU), "GPU");

  drawRingGauge360(58,  132, 38, 8, mon.cpu, neonCyan, bg, "CPU", cS, "%");
  drawRingGauge360(160, 132, 38, 8, mon.ram, neonPurp, bg, "RAM", rS, mon.ramTxt);
  drawRingGauge360(262, 132, 38, 8, mon.gpu, neonPink, bg, "GPU", gS, gtU);

  // Bottom Cyber Net + Disk Bar
  tft.fillRect(10, 192, 300, 38, rgb(14, 18, 32));
  tft.drawRect(10, 192, 300, 38, neonCyan);
  tft.setTextColor(neonCyan, rgb(14, 18, 32));
  char b1[44];
  snprintf(b1, sizeof(b1), "DISK %d%%   |   DN %s   UP %s", mon.disk, mon.netDown, mon.netUp);
  tft.setTextDatum(MC_DATUM);
  tft.drawString(b1, 160, 211, 2);
  tft.setTextDatum(TL_DATUM);
}

// Style 2: Big Desk Clock + Bottom Stat Pills
static void renderMonClock(bool full) {
  uint16_t bg = rgb(8, 10, 14);
  uint16_t cardBg = rgb(18, 22, 31);
  if (full) {
    tft.fillScreen(bg);
    tft.setTextColor(rgb(120, 135, 155), bg);
    tft.drawString("DESK CLOCK", 12, 8, 2);
    tft.fillRoundRect(250, 6, 60, 22, 6, rgb(32, 38, 52));
    tft.setTextDatum(MC_DATUM);
    tft.setTextColor(rgb(235, 242, 255), rgb(32, 38, 52));
    tft.drawString("DECK >", 280, 17, 2);
    tft.setTextDatum(TL_DATUM);
  }

  tft.fillRect(10, 42, 300, 96, bg);
  tft.setTextDatum(MC_DATUM);
  tft.setTextColor(rgb(255, 255, 255), bg);
  tft.drawString(mon.timeStr, 160, 82, 6);
  tft.setTextColor(rgb(96, 165, 250), bg);
  tft.drawString(mon.dateStr, 160, 124, 2);
  tft.setTextDatum(TL_DATUM);

  // 4 Bottom Mini Pills (CPU, RAM, GPU, NET)
  const char* lbls[4] = { "CPU", "RAM", "GPU", "NET" };
  char vals[4][20];
  snprintf(vals[0], 20, "%d%%", mon.cpu);
  snprintf(vals[1], 20, "%d%%", mon.ram);
  if (mon.gpuTemp > 0) snprintf(vals[2], 20, "%d%% %dC", mon.gpu, mon.gpuTemp);
  else snprintf(vals[2], 20, "%d%%", mon.gpu);
  snprintf(vals[3], 20, "%s", mon.netDown);
  uint16_t cols[4] = { gaugeColor(mon.cpu), gaugeColor(mon.ram), gaugeColor(mon.gpu), rgb(56, 189, 248) };

  for (int i = 0; i < 4; i++) {
    int px = 10 + i * 76;
    if (full) {
      tft.fillRoundRect(px, 156, 72, 72, 8, cardBg);
      tft.drawRoundRect(px, 156, 72, 72, 8, rgb(42, 50, 68));
      tft.setTextDatum(MC_DATUM);
      tft.setTextColor(rgb(148, 163, 184), cardBg);
      tft.drawString(lbls[i], px + 36, 174, 2);
    }
    tft.fillRect(px + 4, 188, 64, 34, cardBg);
    tft.setTextDatum(MC_DATUM);
    tft.setTextColor(cols[i], cardBg);
    tft.drawString(vals[i], px + 36, 204, 2);
    tft.setTextDatum(TL_DATUM);
  }
}

static void renderMonitor(bool full) {
  if (mon.mask != lastMonMask || monStyle != lastMonStyle) {
    full = true;
    lastMonMask = mon.mask;
    lastMonStyle = monStyle;
  }
  if (monStyle == 0) { renderMonAida64(full); return; }
  if (monStyle == 1) { renderMonCyber(full);  return; }
  if (monStyle == 2) { renderMonClock(full);  return; }
  // Style 3: Minimal Cards (original)
  uint16_t bg = rgb(8, 9, 12);
  uint16_t cardBg = rgb(18, 22, 31);
  uint16_t border = rgb(40, 48, 66);

  if (full) {
    tft.fillScreen(bg);
    tft.setTextColor(rgb(148, 163, 184), bg);
    tft.setTextDatum(TL_DATUM);
    tft.drawString("PC MONITOR", 10, 8, 2);

    // Top-right tap pill to return to Deck
    tft.fillRoundRect(248, 5, 62, 22, 6, rgb(35, 42, 58));
    tft.drawRoundRect(248, 5, 62, 22, 6, rgb(70, 85, 115));
    tft.setTextColor(rgb(235, 242, 255), rgb(35, 42, 58));
    tft.setTextDatum(MC_DATUM);
    tft.drawString("DECK >", 279, 16, 2);
    tft.setTextDatum(TL_DATUM);
  }

  int curY = 32;

  // Clock & Date card (bit 0)
  if (mon.mask & 1) {
    int ch = 44;
    if (full) {
      tft.fillRoundRect(10, curY, 300, ch, 8, cardBg);
      tft.drawRoundRect(10, curY, 300, ch, 8, border);
    }
    tft.fillRect(18, curY + 6, 175, 32, cardBg);
    tft.setTextColor(rgb(255, 255, 255), cardBg);
    tft.setTextDatum(ML_DATUM);
    tft.drawString(mon.timeStr, 22, curY + ch / 2, 4);

    tft.fillRect(198, curY + 12, 104, 20, cardBg);
    tft.setTextColor(rgb(96, 165, 250), cardBg);
    tft.setTextDatum(MR_DATUM);
    tft.drawString(mon.dateStr, 298, curY + ch / 2, 2);
    tft.setTextDatum(TL_DATUM);
    curY += ch + 6;
  }

  // Collect enabled gauge cards (CPU, RAM, GPU)
  int gauges[3];
  int gCount = 0;
  if (mon.mask & 2) gauges[gCount++] = 0; // CPU
  if (mon.mask & 4) gauges[gCount++] = 1; // RAM
  if (mon.mask & 8) gauges[gCount++] = 2; // GPU

  bool hasNet = (mon.mask & 16) != 0;
  int availH = 234 - curY - (hasNet ? 38 : 0);
  if (gCount > 0 && availH > 32) {
    int cardH = availH;
    if (gCount == 3) {
      // 2 top + 1 bottom or 3 stacked? 2x1 top (CPU, RAM) + 1 full-width bottom (GPU) looks super crisp!
      int h1 = (availH - 6) / 2;
      int wHalf = 147;
      for (int i = 0; i < 3; i++) {
        int gx = (i == 0) ? 10 : (i == 1 ? 163 : 10);
        int gy = (i < 2) ? curY : (curY + h1 + 6);
        int gw = (i < 2) ? wHalf : 300;
        char vbuf[24];
        if (gauges[i] == 0) {
          snprintf(vbuf, sizeof(vbuf), "%d%%", mon.cpu);
          drawMonBarCard(gx, gy, gw, h1, "CPU", vbuf, mon.cpu, gaugeColor(mon.cpu), full);
        } else if (gauges[i] == 1) {
          snprintf(vbuf, sizeof(vbuf), "%d%% (%s)", mon.ram, mon.ramTxt);
          drawMonBarCard(gx, gy, gw, h1, "RAM", vbuf, mon.ram, gaugeColor(mon.ram), full);
        } else {
          if (mon.gpuTemp > 0) snprintf(vbuf, sizeof(vbuf), "%d%%  %dC", mon.gpu, mon.gpuTemp);
          else snprintf(vbuf, sizeof(vbuf), "%d%%", mon.gpu);
          drawMonBarCard(gx, gy, gw, h1, "GPU", vbuf, mon.gpu, gaugeColor(mon.gpu), full);
        }
      }
      curY += availH + 6;
    } else {
      int wCard = (gCount == 2) ? 147 : 300;
      for (int i = 0; i < gCount; i++) {
        int gx = 10 + i * (wCard + 6);
        char vbuf[24];
        if (gauges[i] == 0) {
          snprintf(vbuf, sizeof(vbuf), "%d%%", mon.cpu);
          drawMonBarCard(gx, curY, wCard, cardH, "CPU", vbuf, mon.cpu, gaugeColor(mon.cpu), full);
        } else if (gauges[i] == 1) {
          snprintf(vbuf, sizeof(vbuf), "%d%% (%s)", mon.ram, mon.ramTxt);
          drawMonBarCard(gx, curY, wCard, cardH, "RAM", vbuf, mon.ram, gaugeColor(mon.ram), full);
        } else {
          if (mon.gpuTemp > 0) snprintf(vbuf, sizeof(vbuf), "%d%%  %dC", mon.gpu, mon.gpuTemp);
          else snprintf(vbuf, sizeof(vbuf), "%d%%", mon.gpu);
          drawMonBarCard(gx, curY, wCard, cardH, "GPU", vbuf, mon.gpu, gaugeColor(mon.gpu), full);
        }
      }
      curY += cardH + 6;
    }
  }

  // Network bar (bit 4)
  if (hasNet) {
    int nh = 32;
    if (full) {
      tft.fillRoundRect(10, curY, 300, nh, 8, cardBg);
      tft.drawRoundRect(10, curY, 300, nh, 8, border);
      tft.setTextColor(rgb(148, 163, 184), cardBg);
      tft.setTextDatum(ML_DATUM);
      tft.drawString("NET", 20, curY + nh / 2, 2);
    }
    char nbuf[40];
    snprintf(nbuf, sizeof(nbuf), "DN %s   UP %s", mon.netDown, mon.netUp);
    tft.fillRect(62, curY + 6, 240, 20, cardBg);
    tft.setTextColor(rgb(56, 189, 248), cardBg);
    tft.setTextDatum(MR_DATUM);
    tft.drawString(nbuf, 298, curY + nh / 2, 2);
    tft.setTextDatum(TL_DATUM);
  }
}

static void renderAll() {
  if (displayMode == 1) {
    renderMonitor(true);
    return;
  }
  tft.fillScreen(rgb(8, 9, 12));
  int total = gridRows * gridCols;
  for (int i = 0; i < total && i < MAX_BTNS; i++) {
    drawButton(i, i == activeBtn);
  }
}

// ------------------------------------------------------------------ Config & Serial Commands
static void applyRotation() {
  uint8_t rotTft   = flip180 ? (uint8_t)((ROT_TFT + 2) % 4)   : ROT_TFT;
  uint8_t rotTouch = flip180 ? (uint8_t)((ROT_TOUCH + 2) % 4) : ROT_TOUCH;
  tft.setRotation(rotTft);
  ts.setRotation(rotTouch);
}

static void saveButtonMetaNvs(int idx) {
  char key[8];
  snprintf(key, sizeof(key), "b%d", idx);
  char val[48];
  snprintf(val, sizeof(val), "#%02X%02X%02X|%d|%s", btns[idx].r, btns[idx].g, btns[idx].b, (int)btns[idx].vecType, btns[idx].label);
  nvs.putString(key, val);
}

static void loadAllFromNvs() {
  uint8_t g = nvs.getUChar("grid_r", 2);
  uint8_t c = nvs.getUChar("grid_c", 4);
  if (g >= 1 && g <= 4) gridRows = g;
  if (c >= 2 && c <= 5) gridCols = c;
  uiStyle  = nvs.getUChar("ustyle", 0) ? 1 : 0;
  textMode = nvs.getUChar("tmode", 0);
  if (textMode > 3) textMode = 0;

  uint8_t modeByte = nvs.getUChar("cmode", 0x02);
  swapRB  = (modeByte & 0x01) != 0;
  invDisp = (modeByte & 0x02) != 0;
  tft.invertDisplay(invDisp);

  uint8_t savedBri = nvs.getUChar("bri", 100);
  setBacklight(savedBri, false);

  flip180 = (nvs.getUChar("flip", 0) != 0);
  applyRotation();

  const char* defCols[8] = { "#FF8080", "#8B5CF6", "#808080", "#004080", "#EC4899", "#6366F1", "#00FF40", "#FF0000" };
  for (int i = 0; i < MAX_BTNS; i++) {
    snprintf(btns[i].label, sizeof(btns[i].label), "Btn %d", i + 1);
    parseHexRgb(defCols[i % 8], btns[i].r, btns[i].g, btns[i].b);
    btns[i].hasIcon = false;
    btns[i].vecType = 0;

    char bkey[8];
    snprintf(bkey, sizeof(bkey), "b%d", i);
    String saved = nvs.getString(bkey, "");
    if (saved.length() > 7) {
      const char* s = saved.c_str();
      const char* bar1 = strchr(s, '|');
      if (bar1) {
        parseHexRgb(s, btns[i].r, btns[i].g, btns[i].b);
        const char* bar2 = strchr(bar1 + 1, '|');
        if (bar2) {
          btns[i].vecType = (uint8_t)atoi(bar1 + 1);
          strncpy(btns[i].label, bar2 + 1, sizeof(btns[i].label) - 1);
        } else {
          strncpy(btns[i].label, bar1 + 1, sizeof(btns[i].label) - 1);
          btns[i].vecType = inferVectorIcon(btns[i].label);
        }
        btns[i].label[sizeof(btns[i].label) - 1] = 0;
      }
    }

    char ikey[8];
    snprintf(ikey, sizeof(ikey), "i%d", i);
    if (nvs.getBytes(ikey, iconPool[i], ICON_PIX * 2) == ICON_PIX * 2) {
      btns[i].hasIcon = true;
    }
  }
}

// ------------------------------------------------------------------ Touch Engine
static bool calValid(const int b[4]) {
  return abs(b[2] - b[0]) > 1000 && abs(b[3] - b[1]) > 1000;
}

static int median3(int a, int b, int c) {
  if (a > b) { int t = a; a = b; b = t; }
  if (b > c) { int t = b; b = c; c = t; }
  if (a > b) { int t = a; a = b; b = t; }
  return b;
}

static bool readRawTouch(int& rx, int& ry) {
  if (!ts.touched()) return false;
  TS_Point p1 = ts.getPoint();
  if (p1.z < 180) return false;
  delay(2);
  TS_Point p2 = ts.getPoint();
  delay(2);
  TS_Point p3 = ts.getPoint();
  if (p2.z < 150 || p3.z < 150) return false;

  rx = median3(p1.x, p2.x, p3.x);
  ry = median3(p1.y, p2.y, p3.y);
  return (rx > 50 && rx < 4050 && ry > 50 && ry < 4050);
}

static bool touchReadScreen(int& sx, int& sy) {
  int rx, ry;
  if (!readRawTouch(rx, ry)) return false;
  if (!calValid(calBounds)) {
    calBounds[0] = DEF_RX0; calBounds[1] = DEF_RY0;
    calBounds[2] = DEF_RX1; calBounds[3] = DEF_RY1;
  }
  sx = (int)((long)(rx - calBounds[0]) * 320L / (calBounds[2] - calBounds[0]));
  sy = (int)((long)(ry - calBounds[1]) * 240L / (calBounds[3] - calBounds[1]));
  if (sx < 0) sx = 0; else if (sx > 319) sx = 319;
  if (sy < 0) sy = 0; else if (sy > 239) sy = 239;
  return true;
}

static void waitTouchRelease() {
  unsigned long cleanSince = millis();
  while (millis() - cleanSince < 120) {
    if (ts.touched()) {
      TS_Point p = ts.getPoint();
      if (p.z >= 120) cleanSince = millis();
    }
    delay(15);
  }
}

static void calibrateTouch() {
  uint16_t bg = rgb(8, 9, 12);
  tft.fillScreen(bg);
  drawBoldLine("CALIBRATE TOUCH", 160, 105, 280, true, rgb(255, 255, 255));
  drawBoldLine("Release finger...", 160, 135, 280, false, rgb(148, 163, 184));
  waitTouchRelease();

  const int pts[2][2] = { { 30, 40 }, { 290, 200 } };
  int rawPts[4] = { 0, 0, 0, 0 };

  for (int p = 0; p < 2; p++) {
    tft.fillScreen(bg);
    char msg[32];
    snprintf(msg, sizeof(msg), "Tap dot %d / 2", p + 1);
    drawBoldLine(msg, 160, 120, 280, true, rgb(255, 255, 255));

    tft.drawCircle(pts[p][0], pts[p][1], 9, rgb(255, 255, 255));
    tft.fillCircle(pts[p][0], pts[p][1], 5, rgb(239, 68, 68));

    int rx = 0, ry = 0;
    while (true) {
      if (readRawTouch(rx, ry)) {
        delay(40);
        int rx2 = 0, ry2 = 0;
        if (readRawTouch(rx2, ry2)) {
          rx = (rx + rx2) / 2;
          ry = (ry + ry2) / 2;
          break;
        }
      }
      delay(15);
    }

    rawPts[p * 2]     = rx;
    rawPts[p * 2 + 1] = ry;

    tft.fillCircle(pts[p][0], pts[p][1], 5, rgb(34, 197, 94));
    waitTouchRelease();
  }

  long dx = rawPts[2] - rawPts[0];
  long dy = rawPts[3] - rawPts[1];
  int newBounds[4];
  newBounds[0] = (int)(rawPts[0] - (dx * 30L) / 260L);
  newBounds[2] = (int)(rawPts[0] + (dx * 290L) / 260L);
  newBounds[1] = (int)(rawPts[1] - (dy * 40L) / 160L);
  newBounds[3] = (int)(rawPts[1] + (dy * 200L) / 160L);

  tft.fillScreen(bg);
  if (calValid(newBounds)) {
    memcpy(calBounds, newBounds, sizeof(calBounds));
    nvs.putBytes("cal_v2", calBounds, sizeof(calBounds));
    drawBoldLine("Calibrated OK", 160, 120, 280, true, rgb(34, 197, 94));
  } else {
    calBounds[0] = DEF_RX0; calBounds[1] = DEF_RY0;
    calBounds[2] = DEF_RX1; calBounds[3] = DEF_RY1;
    nvs.putBytes("cal_v2", calBounds, sizeof(calBounds));
    drawBoldLine("Reset default", 160, 120, 280, true, rgb(245, 158, 11));
  }
  delay(600);
  activeBtn = -1;
  needRender = true;
}

static void handleTouch() {
  int x, y;
  unsigned long now = millis();
  if (displayMode == 1) {
    if (touchReadScreen(x, y)) {
      if (now - lastReleaseMs > 200) {
        if (x >= 220 && y <= 45) {
          displayMode = 0;
          renderAll();
          Serial.println("MODE 0");
          waitTouchRelease();
          lastReleaseMs = millis();
        } else if (x < 160 && y <= 45) {
          // Tap top-left title to cycle through the 4 Monitor UI styles!
          monStyle = (uint8_t)((monStyle + 1) % 4);
          renderMonitor(true);
          waitTouchRelease();
          lastReleaseMs = millis();
        }
      }
    }
    return;
  }
  if (touchReadScreen(x, y)) {
    int cellW = 320 / gridCols;
    int cellH = 240 / gridRows;
    int col = x / cellW;
    int row = y / cellH;
    if (col < 0) col = 0; else if (col >= gridCols) col = gridCols - 1;
    if (row < 0) row = 0; else if (row >= gridRows) row = gridRows - 1;
    int idx = row * gridCols + col;

    if (activeBtn == -1) {
      if (now - lastReleaseMs < 80) return;
      activeBtn = idx;
      pressStartMs = now;
      holdCalTriggered = false;
      drawButton(activeBtn, true);
      Serial.println("KEY " + String(activeBtn));
    } else {
      if (activeBtn == 0 && !holdCalTriggered && (now - pressStartMs > 4000)) {
        holdCalTriggered = true;
        calibrateTouch();
      }
    }
  } else {
    if (activeBtn != -1) {
      delay(25);
      if (!touchReadScreen(x, y)) {
        int oldBtn = activeBtn;
        activeBtn = -1;
        lastReleaseMs = millis();
        drawButton(oldBtn, false);
      }
    }
  }
}

static void handleSerialLine(const char* line) {
  if (strncmp(line, "GRID ", 5) == 0) {
    int r = 2, c = 4, st = 0, tm = 0, sw = 0, iv = 1, br = (int)brightness, fl = (flip180 ? 1 : 0);
    int parsed = sscanf(line + 5, "%d %d %d %d %d %d %d %d", &r, &c, &st, &tm, &sw, &iv, &br, &fl);
    if (parsed >= 4) {
      if (r >= 1 && r <= 4) gridRows = (uint8_t)r;
      if (c >= 2 && c <= 5) gridCols = (uint8_t)c;
      uiStyle  = (st == 1) ? 1 : 0;
      textMode = (tm >= 0 && tm <= 3) ? (uint8_t)tm : 0;
      swapRB   = (sw != 0);
      invDisp  = (iv != 0);
      tft.invertDisplay(invDisp);
      setBacklight(br, true);
      if (parsed >= 8) {
        bool newFlip = (fl != 0);
        if (newFlip != flip180) {
          flip180 = newFlip;
          applyRotation();
          nvs.putUChar("flip", flip180 ? 1 : 0);
        }
      }

      nvs.putUChar("grid_r", gridRows);
      nvs.putUChar("grid_c", gridCols);
      nvs.putUChar("ustyle", uiStyle);
      nvs.putUChar("tmode", textMode);
      nvs.putUChar("cmode", (swapRB ? 1 : 0) | (invDisp ? 2 : 0));
      needRender = true;
    }
    Serial.println("ACK");
  } else if (strncmp(line, "FLIP", 4) == 0) {
    bool newFlip = (line[4] == ' ') ? (atoi(line + 5) != 0) : !flip180;
    flip180 = newFlip;
    applyRotation();
    nvs.putUChar("flip", flip180 ? 1 : 0);
    needRender = true;
    Serial.println("ACK");
  } else if (strncmp(line, "BRI ", 4) == 0) {
    int br = atoi(line + 4);
    setBacklight(br, true);
    Serial.println("ACK");
  } else if (strncmp(line, "BTN ", 4) == 0) {
    int idx = -1, vtype = 0, pos = 0;
    if (sscanf(line + 4, "%d %d %n", &idx, &vtype, &pos) == 2 && idx >= 0 && idx < MAX_BTNS) {
      const char* rest = line + 4 + pos;
      const char* bar = strchr(rest, '|');
      if (bar) {
        parseHexRgb(rest, btns[idx].r, btns[idx].g, btns[idx].b);
        strncpy(btns[idx].label, bar + 1, sizeof(btns[idx].label) - 1);
        btns[idx].label[sizeof(btns[idx].label) - 1] = 0;
        btns[idx].vecType = (vtype > 0) ? (uint8_t)vtype : inferVectorIcon(btns[idx].label);
        saveButtonMetaNvs(idx);
        if (!needRender && idx < gridRows * gridCols) {
          drawButton(idx, false);
        }
      }
    }
    Serial.println("ACK");
  } else if (strncmp(line, "ICO ", 4) == 0) {
    int idx = -1;
    int pos = 0;
    if (sscanf(line + 4, "%d %n", &idx, &pos) == 1 && idx >= 0 && idx < MAX_BTNS) {
      const char* b64 = line + 4 + pos;
      if (decodeIconB64(b64, iconPool[idx])) {
        btns[idx].hasIcon = true;
        char ikey[8];
        snprintf(ikey, sizeof(ikey), "i%d", idx);
        nvs.putBytes(ikey, iconPool[idx], ICON_PIX * 2);
        if (!needRender && idx < gridRows * gridCols) {
          drawButton(idx, false);
        }
      }
    }
    Serial.println("ACK");
  } else if (strncmp(line, "ICOCLR ", 7) == 0) {
    int idx = atoi(line + 7);
    if (idx >= 0 && idx < MAX_BTNS) {
      btns[idx].hasIcon = false;
      char ikey[8];
      snprintf(ikey, sizeof(ikey), "i%d", idx);
      nvs.remove(ikey);
      if (!needRender && idx < gridRows * gridCols) {
        drawButton(idx, false);
      }
    }
    Serial.println("ACK");
  } else if (strncmp(line, "MODE ", 5) == 0) {
    uint8_t m = (atoi(line + 5) != 0) ? 1 : 0;
    if (m != displayMode) {
      displayMode = m;
      lastMonMask = -1;
      needRender = true;
    }
    Serial.println("ACK");
  } else if (strncmp(line, "MON ", 4) == 0) {
    // MON mask|HH:MM:SS|dd/MM|cpu|ram|ramTxt|gpu|gpuTemp|netDown|netUp|disk|monStyle
    char buf[140];
    strncpy(buf, line + 4, sizeof(buf) - 1);
    buf[sizeof(buf) - 1] = 0;
    char* tok[12];
    int n = 0;
    char* p = buf;
    while (n < 12) {
      tok[n++] = p;
      char* bar = strchr(p, '|');
      if (!bar) break;
      *bar = 0;
      p = bar + 1;
    }
    if (n >= 10) {
      mon.mask = atoi(tok[0]);
      strncpy(mon.timeStr, tok[1], sizeof(mon.timeStr) - 1); mon.timeStr[sizeof(mon.timeStr) - 1] = 0;
      strncpy(mon.dateStr, tok[2], sizeof(mon.dateStr) - 1); mon.dateStr[sizeof(mon.dateStr) - 1] = 0;
      mon.cpu = atoi(tok[3]);
      mon.ram = atoi(tok[4]);
      strncpy(mon.ramTxt, tok[5], sizeof(mon.ramTxt) - 1); mon.ramTxt[sizeof(mon.ramTxt) - 1] = 0;
      mon.gpu = atoi(tok[6]);
      mon.gpuTemp = atoi(tok[7]);
      strncpy(mon.netDown, tok[8], sizeof(mon.netDown) - 1); mon.netDown[sizeof(mon.netDown) - 1] = 0;
      strncpy(mon.netUp, tok[9], sizeof(mon.netUp) - 1); mon.netUp[sizeof(mon.netUp) - 1] = 0;
      if (n >= 11) mon.disk = atoi(tok[10]);
      if (n >= 12) monStyle = (uint8_t)(atoi(tok[11]) % 4);

      if (histCount < 28) {
        cpuHist[histCount] = (uint8_t)constrain(mon.cpu, 0, 100);
        gpuHist[histCount] = (uint8_t)constrain(mon.gpuTemp > 0 ? mon.gpuTemp : mon.gpu, 0, 100);
        histCount++;
      } else {
        memmove(cpuHist, cpuHist + 1, 27);
        memmove(gpuHist, gpuHist + 1, 27);
        cpuHist[27] = (uint8_t)constrain(mon.cpu, 0, 100);
        gpuHist[27] = (uint8_t)constrain(mon.gpuTemp > 0 ? mon.gpuTemp : mon.gpu, 0, 100);
      }

      if (displayMode == 1 && !needRender) {
        renderMonitor(false);
      }
    }
  } else if (strcmp(line, "RENDER") == 0) {
    needRender = true;
    Serial.println("ACK");
  } else if (strcmp(line, "CAL") == 0) {
    calibrateTouch();
  } else if (strcmp(line, "PING") == 0) {
    Serial.println("READY");
  }
}

static void serialTick() {
  while (Serial.available()) {
    char c = (char)Serial.read();
    if (c == '\n') {
      serBuf.trim();
      if (serBuf.length() > 0) {
        handleSerialLine(serBuf.c_str());
      }
      serBuf = "";
    } else if (c != '\r') {
      if (serBuf.length() < 3600) serBuf += c;
    }
  }
}

void setup() {
  Serial.setRxBufferSize(4096);
  Serial.begin(115200);
  pinMode(PIN_TFT_BL, OUTPUT);
  analogWrite(PIN_TFT_BL, 255);

  tft.init();
  tft.setRotation(ROT_TFT);
  tft.setSwapBytes(true);

  touchSPI.begin(XPT2046_CLK, XPT2046_MISO, XPT2046_MOSI, XPT2046_CS);
  ts.begin(touchSPI);
  ts.setRotation(ROT_TOUCH);

  nvs.begin("deck", false);

  int savedBounds[4] = { 0, 0, 0, 0 };
  if (nvs.getBytes("cal_v2", savedBounds, sizeof(savedBounds)) == sizeof(savedBounds) && calValid(savedBounds)) {
    memcpy(calBounds, savedBounds, sizeof(calBounds));
  } else {
    calBounds[0] = DEF_RX0; calBounds[1] = DEF_RY0;
    calBounds[2] = DEF_RX1; calBounds[3] = DEF_RY1;
    nvs.putBytes("cal_v2", calBounds, sizeof(calBounds));
  }

  serBuf.reserve(3600);
  loadAllFromNvs();
  renderAll();
  Serial.println("READY");
}

void loop() {
  serialTick();
  handleTouch();
  if (needRender) {
    needRender = false;
    renderAll();
  }
  delay(8);
}
