---
name: Battery Monitor
description: A utility-statement for the battery, where every Wh drawn is itemised to a named app and reconciled to the measured total.
colors:
  paper: "#f6f4ef"
  paper-2: "#efece4"
  sheet: "#fbfaf6"
  ink: "#1c1d21"
  ink-2: "#4d4e55"
  ink-3: "#616268"
  leader: "#b9b3a6"
  hair: "#ddd8cc"
  credit: "#2d6a4f"
  credit-wash: "#e1ece5"
  debit: "#c8553d"
  debit-ink: "#a63e28"
  debit-wash: "#f6e4de"
  paper-dark: "#18191c"
  paper-2-dark: "#1f2024"
  sheet-dark: "#1c1d21"
  ink-dark: "#ece8df"
  ink-2-dark: "#bdb8ad"
  ink-3-dark: "#9a968c"
  leader-dark: "#4a4944"
  credit-dark: "#6fbf95"
  credit-wash-dark: "#1f2e27"
  debit-dark: "#e98a72"
  debit-ink-dark: "#f0a08a"
  debit-wash-dark: "#3a2420"
typography:
  display:
    fontFamily: "Archivo, Segoe UI Variable Text, Segoe UI, system-ui, sans-serif"
    fontSize: "56px"
    fontWeight: 600
    lineHeight: 1
    letterSpacing: "-0.03em"
    fontVariation: "'wdth' 88"
  headline:
    fontFamily: "Archivo, Segoe UI Variable Text, Segoe UI, system-ui, sans-serif"
    fontSize: "28px"
    fontWeight: 600
    lineHeight: 1.15
    letterSpacing: "-0.01em"
    fontVariation: "'wdth' 92"
  figure:
    fontFamily: "Archivo, Segoe UI Variable Text, Segoe UI, system-ui, sans-serif"
    fontSize: "40px"
    fontWeight: 600
    lineHeight: 1.05
    letterSpacing: "-0.02em"
    fontVariation: "'wdth' 88"
  title:
    fontFamily: "Archivo, Segoe UI Variable Text, Segoe UI, system-ui, sans-serif"
    fontSize: "20px"
    fontWeight: 600
    lineHeight: 1.45
    letterSpacing: "-0.01em"
  body:
    fontFamily: "Archivo, Segoe UI Variable Text, Segoe UI, system-ui, sans-serif"
    fontSize: "14px"
    fontWeight: 400
    lineHeight: 1.45
    fontFeature: "'tnum'"
  label:
    fontFamily: "Archivo, Segoe UI Variable Text, Segoe UI, system-ui, sans-serif"
    fontSize: "12px"
    fontWeight: 600
    lineHeight: 1.45
    letterSpacing: "0.07em"
rounded:
  none: "0px"
  dot: "50%"
spacing:
  s1: "4px"
  s2: "8px"
  s3: "12px"
  s4: "16px"
  s5: "24px"
  s6: "32px"
  s7: "48px"
components:
  button-default:
    backgroundColor: "transparent"
    textColor: "{colors.ink}"
    rounded: "{rounded.none}"
    padding: "4px 10px"
    height: "28px"
  button-default-hover:
    backgroundColor: "{colors.paper-2}"
  button-primary:
    backgroundColor: "{colors.ink}"
    textColor: "{colors.paper}"
    rounded: "{rounded.none}"
    padding: "4px 10px"
    height: "28px"
  button-kill:
    backgroundColor: "transparent"
    textColor: "{colors.debit-ink}"
    rounded: "{rounded.none}"
    padding: "4px 10px"
    height: "28px"
  button-kill-hover:
    backgroundColor: "{colors.debit-ink}"
    textColor: "#ffffff"
  segmented-selected:
    backgroundColor: "{colors.ink}"
    textColor: "{colors.paper}"
    padding: "6px 14px"
  chip-selected:
    backgroundColor: "{colors.ink}"
    textColor: "{colors.paper}"
    padding: "4px 10px"
  box:
    backgroundColor: "{colors.sheet}"
    textColor: "{colors.ink}"
    rounded: "{rounded.none}"
    padding: "16px"
  statement-row-flagged:
    backgroundColor: "{colors.debit-wash}"
    textColor: "{colors.ink}"
  input-search:
    backgroundColor: "{colors.sheet}"
    textColor: "{colors.ink}"
    rounded: "{rounded.none}"
    padding: "6px 10px"
---

# Design System: Battery Monitor

## Overview

**Creative North Star: "The Utility Statement"**

The battery is an account. Charging is a credit, draining is a debit, and every Wh drawn is itemised to a named app and reconciled to the measured total. The interface is a printed utility statement for one technical reader: warm paper, near-black ink, a heavy rule under the header, dotted leader rows between a name and its figure, and square-cornered ruled boxes instead of cards.

Density is high and calm. Figures are tabular and right-aligned so columns add up by eye. Colour is rationed to meaning: green marks credit and charging, rust marks a flagged debit, and everything else is ink on paper. Dark theme keeps the same logic with warm off-white ink on a near-black sheet.

Every per-app number is an estimate and says so; the total at the battery is measured and always reconciles to the lines above it.

**Key Characteristics:**
- Paper ground, ink rules, no cards, no rounding.
- Dotted leaders and tabular numerals carry the structure.
- Green means credit, rust means flagged debit, nothing else is coloured.
- One variable family (Archivo), varied by width and weight rather than by a second face.
- Charging, draining and asleep differ by pattern and label as well as colour.

## Colors

A restrained statement palette: warm paper and ink, with one green and one rust used only for meaning.

### Primary
- **Ledger Ink** (#1c1d21): text, the 2px header rule, box borders, selected segmented and chip fills, the primary button.
- **Credit Green** (#2d6a4f): charging, credits, the current-nav underline, focus ring, switch-on state, selection highlight.

### Secondary
- **Flag Rust** (#c8553d): borders and icons of flagged debits and the stuck-process warning. Its text-safe sibling **Debit Ink** (#a63e28) carries rust text, the Kill button and flagged toggles.

### Neutral
- **Statement Paper** (#f6f4ef): page ground.
- **Paper Shade** (#efece4): hover fills, flyout footer.
- **Sheet** (#fbfaf6): boxes, inputs, report panels, confirmation rows.
- **Secondary Ink** (#4d4e55) and **Tertiary Ink** (#616268): supporting text, captions, notes.
- **Leader Tan** (#b9b3a6): dotted leaders, chip and ghost-button borders, scrollbar thumb.
- **Hair** (#ddd8cc): quiet dividers.
- **Credit Wash** (#e1ece5) and **Debit Wash** (#f6e4de): row and switch washes behind credit or flagged lines.

Dark theme values live as the `-dark` tokens in the frontmatter (paper #18191c, ink #ece8df, credit #6fbf95, debit #e98a72, debit text #f0a08a).

### Named Rules
**The Two Meanings Rule.** Green is credit, rust is flagged debit. Neither is decoration, and no third hue is added.

**The Not-Colour-Alone Rule.** Charging is a thick solid green line, draining a thinner ink line, asleep a hatch, forecast a dashed line. Each also carries a text label.

## Typography

**Display Font:** Archivo (variable woff2, self-hosted, with Segoe UI Variable Text, Segoe UI, system-ui)
**Body Font:** Archivo, same stack
**Label/Mono Font:** none; numerals are Archivo tabular figures

**Character:** One grotesque, expressed through width and weight. Headlines and big figures use narrowed widths (wdth 88 to 92) for a compact ledger feel; the brand mark is narrowed, bold and uppercase.

### Hierarchy
- **Display** (600, 56px, 1.0, -0.03em, width 88): the balance figure in the Balance now box only.
- **Headline** (600, 28px, 1.15, width 92): period or view heading (h1). Report and health figures use 40px at width 88.
- **Title** (600, 20px, width 92): h2 section titles.
- **Body** (400, 14px, 1.45): table cells, rows, notices. Supporting text 13px; captions and notes 12px. Descriptive copy stays within 70ch.
- **Label** (600 to 700, 12px, 0.07 to 0.09em, uppercase): table column heads and the captions that title side boxes.

### Named Rules
**The Tabular Rule.** All numerals are tabular and right-aligned in columns so figures add up by eye.

**The One Family Rule.** Archivo carries everything. Hierarchy comes from size, weight and width, not from a second face.

## Layout

A two-column statement: a fluid main column and a fixed 340px right column of boxes, inside a 1520px maximum width with 32px outer padding. Below 1180px the view collapses to one column. Single-purpose views drop the side column. The sticky 56px top bar holds the brand, section nav and live status.

Spacing runs on a 4px scale (4, 8, 12, 16, 24, 32, 48). Rows are 9px vertical padding with a dotted bottom rule. Sections are separated by 24 to 32px, not by decoration. Grids of figures use auto-fit columns with a 320px minimum.

## Elevation & Depth

Flat by default. Depth is carried by ink rules and tonal shifts between paper and sheet, not by shadow. Only transient overlays lift: the tray flyout and the alert toast use a single large soft shadow (`0 14px 40px rgba(0,0,0,.22)` and `.18`), and the tray button a small one (`0 6px 18px rgba(0,0,0,.18)`).

### Named Rules
**The Flat Paper Rule.** Inline boxes, rows and buttons carry no shadow. A shadow means the surface floats above the page and will go away.

## Shapes

Square. Every box, button, input, chip, segmented control, switch and tag has a 0 radius and a 1px ink or leader border. The only round element is the 7px live-status dot. Rules vary by weight to mean rank: 2px under the header and above totals, 1px under table heads and around boxes, dotted for leaders between lines.

### Named Rules
**The Ruled Box Rule.** Group with a 1px ink border on sheet colour, never with a rounded, shadowed card.

## Components

### Buttons
- **Shape:** square, 1px ink border, 28px minimum height, 4px 10px padding, 12px text at weight 500.
- **Default:** transparent with ink border; hover fills Paper Shade.
- **Primary:** Ledger Ink fill with paper text; hover lightens to Secondary Ink.
- **Kill:** Debit Ink text on a rust border; hover and focus fill solid Debit Ink with white text. Row actions stay hidden until row hover or focus, except on the flagged line where they are always visible.
- **Ghost (header):** 1px Leader Tan border, 12px text; hover darkens border and text to ink.

### Segmented control and chips
- **Segmented:** one ink-bordered strip with ink dividers; the pressed segment inverts to ink fill with paper text.
- **Chip:** Leader Tan border, 12px; pressed chips invert like the segment.

### Statement table
- Column heads are 12px uppercase with a 1px ink rule; cells have dotted bottom rules. Child rows indent 34px then 58px. The flagged line takes Debit Wash and a rust share bar. The total row has a 2px ink rule above and bold figures. Name cells run a dotted leader to the figure.
- Process tags are 11px uppercase with a 1px border: dashed for hidden, ink-grey for service, rust for elevated.

### Boxes
- Sheet fill, 1px ink border, 16px padding. Titled by a 12px uppercase caption. Content is rows separated by dotted rules, label left and figure right.

### Inputs and switches
- **Search and number fields:** Sheet fill, 1px ink border, 6px 10px padding; focus shows a 2px Credit Green outline with 2px offset.
- **Switch:** 36 by 20 square track; on state takes Credit Wash fill and a green border and knob, sliding 16px in 160ms.

### Balance line (signature)
An SVG line of charge over the day: drains in ink, charges in thick green, asleep spans hatched, forecast dashed, the low point flagged in rust. Dragging a span re-itemises the statement beneath it, and the total line always reconciles.

### Tray flyout and toast
360px sheets on paper with an ink border, a 2px ink rule under the header, a Paper Shade footer, and the only shadows in the system. They enter with a 200ms fade-and-rise; reduced motion removes all animation.

## Do's and Don'ts

### Do:
- **Do** keep every box square with a 1px ink border on Sheet, and title it with a small uppercase caption.
- **Do** right-align tabular figures and join names to figures with a dotted leader.
- **Do** use Credit Green only for credit, charging and focus or selection, and Flag Rust only for flagged debits and destructive actions.
- **Do** label per-app energy as an estimate and totals as measured, and mark synthetic data as sample data.
- **Do** confirm destructive actions inline in a Sheet row before they run.
- **Do** pair every colour state with a pattern, weight or label.

### Don't:
- **Don't** use rounded cards, soft inline shadows, gradients or glass on inline surfaces.
- **Don't** add a third accent hue or colour a figure for decoration.
- **Don't** introduce a second typeface or proportional numerals in columns.
- **Don't** show a chart without a text equivalent or a reconciling total.
- **Don't** act automatically on the protected list.
