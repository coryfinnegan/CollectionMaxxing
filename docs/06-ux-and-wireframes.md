# 06 — UX and wireframes

High-fi mockups and low-fi wireframes are on the design canvas: <https://claude.ai/artifact/FBBMc4KUa33nCXaHLpCZhe>.
This doc holds the same screens as ASCII wireframes plus the interaction rules behind them. These rules are what the implementation and tests follow.

## UX principles

1. **One scanner, no modes.** Scan is the centre tab. You point the camera at barcodes, a single cart or sleeve, or a whole shelf, and it works out which it's looking at. There's nothing to pick. Later it can also be an iOS Control Center button and an Action Button shortcut.
2. **Never block on the network.** Codes appear on the receipt the instant they're decoded. Titles fill in as they resolve.
3. **Review before commit, but make the happy path one tap.** If everything matched, the button just says **Add 12 items**.
4. **Duplicates are surfaced, never silently added.**
5. **One-handed and basement-proof.** Controls are bottom-anchored, the torch is one tap, and haptics and sound confirm every scan.
6. **Covers are the interface.** Minimal chrome; the art carries the screen.
7. **Plain words.** Sentence case and verbs that say what happens. The button that says **Add 12 items** produces a toast that says **Added 12 items**.

## Visual direction (used by the mockups)

**Concept: the shelf and the receipt.** The library is drawn as shelves: covers keep their real proportions and sit on a common baseline, so a VHS clamshell stands taller than a paperback and an N64 cartridge is wider than tall. Scanning borrows the checkout counter: every barcode prints a line onto a **receipt tray** that grows at the bottom of the scanner. That receipt is the one bold element. Everything else stays quiet so the cover art can be loud.

| Token | Value | Use |
|---|---|---|
| `ground` | `#F3F4F6` | App background |
| `surface` | `#FFFFFF` | Sheets, cards, table |
| `ink` | `#1A1C22` | Primary text |
| `muted` | `#5E6472` | Secondary text (5.9:1 on white) |
| `line` | `#DADDE3` | Dividers, shelf baselines |
| `scan` | `#2348D8` | Primary actions, matched state |
| `sticker` | `#F26B1D` (fill) / `#B9480A` (text) | Needs attention: ambiguous, already owned |
| `laser` | `#FF2D3A` | Live scan line only |
| `receipt` | `#FBFBF7` | Receipt tray paper |

**Type:** *Archivo* (variable width). The condensed bold cut is for titles and headings, a nod to spine lettering; the normal width is for body text. *IBM Plex Mono* is used **only** inside the receipt tray.

**States:** each is distinguished by colour **and** icon **and** word, never colour alone:
matched = blue + check + "Ready"; needs a pick = orange + split arrow + "Pick one"; not found = grey outline + question mark + "Not found"; already owned = orange sticker + "You own 1".

## Navigation map

```mermaid
flowchart TD
  Pair[Pair with your server] --> Library
  subgraph Tabs
    Library --> Item[Item detail]
    Item --> Edit[Edit item]
    Item --> Rematch[Change match]
    Scan[Scanner] --> Review
    Scan --> Detail[Result detail]
    Detail --> Review
    Review --> Library
    Me --> Locations
    Me --> Export
    Me --> Devices[Signed-in devices]
    Me --> Delete[Delete account]
  end
```

**iOS tabs:** Library · Scan · Me (native tab bar with SF Symbol icons; a "Scan a barcode" glass pill above the bar promotes scanning).
**Web sidebar:** Library · Wishlist · Lent out · Locations · Members · Import / export · Settings. There's no scanning on the web; it's an iPhone feature.

---

## iOS screens

### M1 · Pair with your server (first launch)

```
┌──────────────────────────────────────┐
│                                      │
│  CollectionMaxxing                   │
│  Pair this iPhone with your library. │
│                                      │
│  1. On your computer, open           │
│     https://pc.tailnet.ts.net        │
│  2. Settings → Devices → Add a device│
│  3. Scan the QR code shown there     │
│                                      │
│ ┌──────────────────────────────────┐ │
│ │          Scan QR code            │ │
│ └──────────────────────────────────┘ │
│        Enter a 6-digit code          │
└──────────────────────────────────────┘
```

- The QR code holds your server's address and a single-use token that's valid for 2 minutes, so there's nothing to type.
- After pairing: **Use Face ID to open CollectionMaxxing?** (recommended), then the empty Library with **Scan your first shelf**.
- There is no setup step. The first sign-in creates your account, and a new account lands on **Welcome** (see *Welcome, create and join* below).

### M2 · Library

```
┌──────────────────────────────────────┐
│ Library                      ⇅  ⋯    │
│ ┌──────────────────────────────────┐ │
│ │ ⌕  Search 1,284 items            │ │
│ └──────────────────────────────────┘ │
│ (All) (Games 412) (Movies 538) (Bo…  │
│  Owned ▾    Any location ▾           │
│                                      │
│            ┌────┐                    │
│  ┌────┐    │VHS │   ┌──────┐         │
│  │book│    │    │   │ N64  │         │
│  │    │    │    │   │ cart │         │
│ ═╧════╧════╧════╧═══╧══════╧══════   │  ← shelf baseline
│  Dune       Back to   Super Mario    │
│  Paperback  the Future N64           │
│             VHS                      │
│                                      │
│  (next shelf row…)                   │
├──────────────────────────────────────┤
│   Library      (  Scan  )      Me    │
└──────────────────────────────────────┘
```

- The filter chips scroll horizontally, and their counts update live. Long-press a cover for quick actions: move, lend, delete.
- Sort: recently added (default), title, year, platform.
- **Empty state:** "Nothing here yet. Point your camera at a shelf or a stack of cases." [Scan your first shelf]

### M3 · Scanner (one screen for everything)

```
┌──────────────────────────────────────┐
│ ⌂        ( Seeing: shelf )     Torch │
│  ┌                              ┐    │
│    ▌▌▐▌▌▐▐▌▌▌▐▌▐▌▌▌▐▌▌▌▐▌▌▐▌▌▐▌      │  ← live camera: barcodes read on
│    ▌▌▐▌▌▐▐▌▌▌▐▌▐▌▌▌▐▌▌▌▐▌▌▐▌▌▐▌      │     sight; pictures snap when steady
│            ( ✓ Nice scan! )          │  ← instant confirmation
│  └                              ┘    │
│ ┌──────────┐ ┌──────────┐ ┌────────  │  ← result cards, newest first,
│ │ Dune     │ │ Mario 64 │ │ Ghostbu  │     swipe through; tap for detail
│ │ Paperbk  │ │ N64 cart │ │ VHS      │
│ │ You own 1│ │ + Add    │ │ + Add    │
│ └──────────┘ └──────────┘ └────────  │
│   Photos       ( ◯ )        Torch    │  ← import from Photos · shutter
│ ──────────────────────────────────── │
│ 17 items · 2 processing    Review ›  │  ← opens Review
└──────────────────────────────────────┘
```

This follows the Flippr scanner from the reel you shared: aim, get an instant **"Nice scan!"**, and keep going while results stream in as cards. What's different here is that there's **no category picker**. The scanner works out what it's looking at.

- **Barcodes** are read the instant they're in view, as many as fit in the frame. No tap.
- **No barcode in view?** When the camera is steady on something with a title (a cart, a sleeve, a box, a disc, a shelf), it takes a picture by itself. The big shutter does the same on demand. It never snaps the same view twice, and a barcode in view always wins.
- **Result cards**, newest first. Each card has the artwork, the title, the format or platform, and either **"You own 1"** (with two short haptic taps) or **+ Add** / **Wishlist**. **+ Add** adds that one item right away; otherwise everything waits for Review. Tap a card for its detail (M4).
- **Status bar:** "17 items · 2 processing". **Review ›** batch-adds the lot. There is no list to pull up (#451): scanning the same code again says "Already in this scan. Add copies in Review."
- **Photos:** import shelf pictures you've already taken, several at once.
- **After a shutter snap of a shelf, your photo stays on screen** in the camera's place, each spine found so far outlined in amber. One line under it says where the read is: "Reading the shelf…", then "About 12 found" while it is still coming in, then "12 found". Two buttons work from the first moment: **Keep scanning** puts the camera back, and **Review** (with the scan's count) opens Review. Auto-snap and barcode reads pause while the photo is held. A phone row with no box is counted but not outlined.
- Closing the scanner with unreviewed items asks **Review**, **Keep for later** or **Discard**. At a thrift store: scan, read the cards, close, Discard.
- Loose carts use **your photo as the cover** by default, because box art doesn't look like the cart on your shelf.

### M4 · Result detail (tap a card)

```
┌──────────────────────────────────────┐
│ ‹                              ⋯     │
│ ┌──────────────────────────────────┐ │
│ │ ▌▌▐▌▌▐▐▌┏━┓▌▐▌▐▌▌▌▐▌▌▌▐▌▌▐▌      │ │  ← your photo, with this item
│ │ ▌▌▐▌▌▐▐▌┃ ┃▌▐▌▐▌▌▌▐▌▌▌▐▌▌▐▌      │ │     boxed so you can find it
│ │ ▌▌▐▌▌▐▐▌┗━┛▌▐▌▐▌▌▌▐▌▌▌▐▌▌▐▌      │ │     on the shelf
│ └──────────────────────────────────┘ │
│   ‹  3 of 12 in this photo  ›        │  ← swipe: the box moves
│ ┌────┐  Hyperion                     │
│ │ cv │  Dan Simmons, 1989            │
│ │    │  Paperback                    │
│ └────┘  Wrong item? Fix it           │
│ ──────────────────────────────────── │
│  Not in your library                 │
│  [ + Add to library ]  [ Wishlist ]  │
└──────────────────────────────────────┘
```

- The box *is* the text column or rectangle the phone found, so it's exact. The box is drawn on the phone, on its own copy of the photo.
- **Wrong item? Fix it** opens the alternatives and search (the same as Pick one in Review).
- For a single-item picture (one cart, one sleeve), the photo shows that item and the counter is hidden.
- If you already own it, the bottom section says **"You own this: Living room › Shelf 2"** instead of the add buttons.

### M5 · Review

```
┌──────────────────────────────────────┐
│ ‹  Review                     14     │
│ Add to   Living room › Shelf 2    ▾  │
│ Status   Owned                    ▾  │
│ ──────────────────────────────────── │
│ Ready · 11                           │
│ ☑ [cv] Super Mario 64   N64 · 1996   │
│ ☑ [cv] Metroid Prime    GCN · 2002   │
│ …                                    │
│ Pick one · 2                         │
│ ☐ [cv] Alien  →  Alien (1979) DVD    │
│                  Aliens (1986) DVD   │
│                  Alien 3 (1992) DVD  │
│ Not found · 1                        │
│ ☐ [ ? ] "SPACE MUTINY" (from spine)  │
│         [Search]  [Snap cover]       │
│ You own these · 1                    │
│ ☐ [cv] Dune  Paperback  · Shelf 2    │
│         [Skip]  [Add another copy]   │
│ ──────────────────────────────────── │
│ ┌──────────────────────────────────┐ │
│ │          Add 11 items            │ │
│ └──────────────────────────────────┘ │
└──────────────────────────────────────┘
```

- The groups are ordered by how much attention they need. **Ready** is collapsed into a single line once there are more than 20 items.
- **Add to** and **Status** apply to all lines. Any line can override them.
- Tapping a row opens the candidate sheet: alternatives, edit format/platform/edition, copies, condition.
- The button count always equals the checked rows. After commit: toast "Added 11 items", with an **Undo** that lasts 10 seconds.
- **Copies:** "More copies" and "Fewer copies" change the number on the row at once, from 1 to 99, and Add creates the number shown. A change that cannot be saved before Add goes back, with a message.
- **Only the person's answer adds a row.** An edition the server suggests is not added until you answer the card or tap the edition, and a card that comes up because you rejected another starts unticked.
- **When the answer to Add or Undo is lost**, the app says only what it knows: "Couldn't confirm the add. Tap Add again. Nothing is added twice." and "Couldn't confirm the undo. Tap Undo again." After a second Add it names what is missing: "Added 1 item. 1 title was left out."
- **A code read just before Add** that the Add did not include goes to the next scan once Undo is no longer offered. After an Undo it comes back with the reopened scan.

**On a phone, Review is a walk, one card at a time (#833).** The list above is what a wide screen shows, and what **See all** opens on a phone.

```
┌──────────────────────────────────────┐
│ ‹  Review                            │
│ 4 of 12                       Undo   │
│ ▓▓▓▓▓▓▓┏━━━━┓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓ │  ← your shelf photo: this spine lit,
│ ▓▓▓▓▓▓▓┃    ┃▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓ │    the rest dimmed
│ ▓▓▓▓▓▓▓┗━━━━┛▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓▓ │
│ [ the spine, turned upright        ] │
│ ┌────────┐  Suddenly You             │
│ │ cover  │  Lisa Kleypas             │
│ │ 160 pt │  2001 · Paperback         │
│ └────────┘                           │
│ Other matches                        │
│ [c] Suddenly You Now · Kleypas       │
│ ──────────────────────────────────── │
│ ┌──────────────────────────────────┐ │
│ │        Add to collection         │ │
│ └──────────────────────────────────┘ │
│ [Skip]           Fix it              │
└──────────────────────────────────────┘
```

- **Only the rows that need you are walked:** Pick one, Not found, and reads that are not sure enough to tick by themselves (every row from the server's shelf read is one). Confident rows wait on the end screen behind **Check them**.
- **The photo band** shows your own photo zoomed onto the item: at least 48 pt wide with a few neighbours each side, an amber outline on all four sides, everything else dimmed, no bars. A place the PC's reader gave is approximate (it can be a spine off on a crowded shelf), so it is drawn apart from an exact one: a dashed pale outline with a lighter dim, the line "About here.", no upright spine, no "Your photo" and no "3rd from left" (#900). The scan screen and the item's photo draw such a place the same way, under the exact outlines. A row with no known place shows the whole photo and says "Found in this photo. The server didn't mark where." Under an exact place, the spine is drawn upright so the title reads.
- **The match** is a large cover with its facts. Other matches are listed under it as small rows under "Other matches"; tapping one shows it, and only **Add to collection** decides. With no cover art the spine takes the space; with no photo either the card says "No photo for this one."
- **Add to collection** tells the server at once (so a later server read cannot skip it), **Skip** leaves the row out with Put back, **Fix it** opens the other matches and search, with the rest behind **More ways to fix**. The answers sit in one row pinned at the bottom: **Add to collection** (a row you own says **Add another copy**; a row with no match says **Search**) over **Skip** and **Fix it**. **Undo** steps back one card. Answers are held for a moment after each tap, so a double tap cannot answer a card you have not seen.
- **Order:** photos newest first; in a photo, one shelf at a time from the top, left to right, a stack top to bottom. Where the walk comes to a photo from before today, its first card carries a line, "From 22 Nov" (the date in the phone's own format; the year is added for another year). Late rows from the server join the end: "Still reading 1 photo. Its finds join the end."
- **The end screen:** "That's everything that needed you.", the counts ("25 matched by themselves. Check them", "3 you picked", "2 you own. Not added. Check them"), the skipped rows, Add to and Status, the one **Add 28 items** button, and **See all 33**. Add is never automatic.
- The walk is saved per scan, so it survives the app being closed, and is wiped on sign-out. Tablet-width and wide windows keep the list (a layout rule, not a mode).

### M6 · Item detail

One layout, no modes (#896). At most two buttons in the action row; everything else is behind **More**.

```
┌──────────────────────────────────────┐
│ ‹  The Matrix                        │
│    DVD · 1999 · Warner               │
│          ┌──────────┐                │
│          │  cover   │                │
│          └──────────┘                │
│  The Wachowskis                      │
│ ┌────────────────┐┌────────────────┐ │
│ │      Edit      ││    Lend it     │ │
│ └────────────────┘└────────────────┘ │
│  Your copy                           │
│  Status         Owned                │
│  Location       Living room › Shelf 2│
│  Condition      Good                 │
│  Acquired       Jun 2, 2024          │
│  Tags           sci-fi               │
│  Notes          Slipcover missing    │
│ ──────────────────────────────────── │
│  Also in your library                │
│  [cv] The Matrix · VHS · Shelf B     │
│ ┌──────────────────────────────────┐ │
│ │              More                │ │
│ └──────────────────────────────────┘ │
└──────────────────────────────────────┘
```

- **The action row** holds the next sensible move first: **Edit** on an item you own, or **I got it**, **Found it**, **Got it back** beside **Edit** on a wishlist, missing, lent or sold item. A viewer sees no action row.
- **Lend it** opens a small sheet, "Lent to", and saves the status, the name and the date in one step, with Undo ("Lent to Sam"). Reminders come in v1.1.
- **Your copy** always shows Status, and the other rows only when they are set. **Location** opens the Move sheet; an owned item with no place says "Not placed" so it stays reachable.
- **Edit** also changes what the item is (#897): format, platform and edition. Condition, location, notes and everything else about your copy is kept.
- **More** holds the rare moves: on an owned item Mark as missing and Sold or gave it away, plus Scan the barcode on the phone when the edition was never checked. **Delete** is always last, in the danger style. Delete asks first ("Delete The Matrix?", **Delete** / **Keep it**); a deleted item goes to "Recently deleted" for 30 days, and Undo works as before.
- When the edition was never checked, the screen says "Edition not checked" below the cover, with **Scan the barcode** under it on the phone.
- **Added by** (once your library has more than one member) is planned, not built yet.

### M7 · Me

```
┌──────────────────────────────────────┐
│ Me                                   │
│  [Your name]   Paired: this iPhone   │
│  1,284 items · 3 members             │
│ ──────────────────────────────────── │
│  Locations                         › │
│  Export my data                    › │
│  Devices and browsers              › │
│  Recognition                       › │
│  About and data sources            › │
│ ──────────────────────────────────── │
│  Sign out                            │
│  Delete account                      │
└──────────────────────────────────────┘
```

- **Recognition** says what reads shelves and covers: the library's server, or the printed text on this iPhone. It says "your library's server", not "your PC", because a family member's library is on someone else's.
- **While the server reads a cover** the scanner and Review show it as being read and no guess that may change. When the phone read something, that shows after 20 seconds at most; a photo with no readable text stays "being read" until the server answers or the app gives up asking. Photos still being read hold Add back, with a second button to add without them. A photo nothing could read leaves a line that stays until it is tapped. Photos auto-snap took by itself leave none.
- **Security:** Face ID app lock on/off; **Unpair this iPhone**.
- **Members** are managed on the web; the phone just shows the count.
- **Delete account** shows what will happen (your library and photos are deleted within 30 days, and this can't be undone), then requires a fresh sign-in.

---

## Welcome, create and join (web and iPhone; [15](15-onboarding.md))

```
┌──────────────────────────────────────┐
│ Welcome, Ana                         │
│ You're signed in with Google as      │
│ you@example.com.                     │
│ ┌──────────────────────────────────┐ │
│ │        Create your library       │ │
│ └──────────────────────────────────┘ │
│ ┌──────────────────────────────────┐ │
│ │         Join a library           │ │
│ └──────────────────────────────────┘ │
│          Use another account         │
└──────────────────────────────────────┘
```

- **Create your library:** field "Library name", prefilled "Ana's library". Button **Create library**. At the limit: "You already own 3 libraries, which is the most you can have."
- **Join a library:** "Paste the invite link or type the code you were sent." The preview reads "Join Cory's library as Editor". Button **Join**. A bad code: "That invite doesn't work. Ask for a new one."
- **Library switcher:** each library's name with your role under it. **New library** and **Join a library** sit under the list. With one library the switcher doesn't show.
- **Leave library** (Settings, for non-owners): "You'll lose access to {library}. Your account stays." A library's last owner can't leave.
- **Invite created:** the link, the QR code and "Or tell them this code: ABCD-EFGH-JK". It is shown once.
- **Use another account** signs out of Auth0, so the account picker shows again.

## Web screens

### W1 · Library table

```
┌───────────────┬──────────────────────────────────────────────────────────────┐
│ Collection-   │ Library                     [⌕ Search 1,284]     [+ Add item] │
│ Maxxing       │ Kind ▾  Format ▾  Platform ▾  Location ▾  Status ▾   ▦ / ☰   │
│               │ ┌──┬──────┬────────────────────┬────────┬─────────┬────┬────┐ │
│ Library       │ │☐ │cover │ Title              │ Format │Platform │Year│Loc │ │
│ Wishlist      │ ├──┼──────┼────────────────────┼────────┼─────────┼────┼────┤ │
│ Lent out      │ │☑ │ [ ]  │ Super Mario 64     │ Cart   │ N64     │1996│GR›1│ │
│ Locations     │ │☑ │ [ ]  │ Metroid Prime      │ Disc   │ GameCube│2002│GR›1│ │
│ Members       │ │☐ │ [ ]  │ Dune               │ Pbk    │ —       │1965│LR›2│ │
│ Import/export │ │…                                                          │ │
│ Settings      │ └──────────────────────────────────────────────────────────┘ │
│               │ 2 selected   [Move to…] [Set status…] [Add tag…] [Delete]   │
└───────────────┴──────────────────────────────────────────────────────────────┘
```

- Column chooser; sort by any column; shift-click range select; inline edit of location and status.
- The grid view (▦) uses the same shelf-baseline layout as iOS.
- At phone widths the sidebar collapses to a top bar and the table scrolls horizontally inside its box.

### W2 · No scanning on the web

The web app is for browsing and managing the library. **+ Add item** opens typed search, or a manual entry when the catalog has nothing. Bulk adds come from CSV import. All camera and recognition features are iPhone-only.

### W3 · Members (owner only)

```
┌───────────────┬──────────────────────────────────────────────────────────────┐
│ Collection-   │ Members                                       [+ Invite]     │
│ Maxxing       │                                                              │
│               │ Name           Role        Devices        Last seen          │
│ Library       │ Cory (you)     Owner       iPhone, PC     now                │
│ Wishlist      │ Sam            Editor ▾    iPhone         2 h ago  Remove    │
│ Lent out      │ Alex           Viewer ▾    web only       Tue      Remove    │
│ Locations     │                                                              │
│ Members       │ Pending invites                                              │
│ Import/export │ Jordan · Viewer · expires in 6 days  [Copy link] [Revoke]    │
│ Settings      │                                                              │
└───────────────┴──────────────────────────────────────────────────────────────┘
```

- **+ Invite** asks for a name and a role, then shows a link and a QR code:
  - **Editor** can scan, add and edit.
  - **Viewer** can browse and check "do I own this?".
- The link works once, for 7 days, and only from your tailnet, so add the person to Tailscale first. The page reminds you.
- A role change takes effect immediately.
- **Remove** asks you to confirm, then signs that person out everywhere. The items they added stay.
- Members who aren't the owner see a read-only list.

---

## Key flows

### First run

Pair with the QR code from the web app → Face ID app lock (optional) → empty Library → **Scan your first shelf** → camera permission prompt (explained first: "CollectionMaxxing uses the camera to read barcodes and photograph your shelves. Photos stay on your phone.") → the scanner.

### Add a family member

1. In the Tailscale admin console, **Invite user**. The free plan covers up to 6 people.
2. On the web: Settings → **Members** → **+ Invite** → "Sam", **Editor** → send Sam the link.
3. Sam opens it and taps **Create passkey**. Sam is now in your library.
4. To scan, Sam installs the app from TestFlight (you add Sam as a tester in App Store Connect) and pairs it from Settings → Devices → **Add a device**, the same way you did.

### Batch a box of games

Open Scan → lay 8 cases face-down → hold the phone 30–40 cm above → 8 lines print onto the receipt → swap in the next 8 → … → **Review 40 items** → set **Add to: Garage › Bin 4** → **Add 39 items** (1 already owned, skipped).

### A box of loose cartridges

Scan → hold up the first cart → it snaps by itself → hold up the next cart → … Each picture prints onto the receipt and resolves within a few seconds → after 12 carts, **Review 12 items** → two land in **Pick one** (*Super Mario 64* vs *Super Mario 64 DS*-style near-misses), shown with artwork beside your photo → **Add 12 items** with completeness already set to *Cart only*.

### A VHS bin with no barcodes

Scan → hold up each sleeve (it snaps by itself) → films resolve by title and artwork; studio and edition are read from the sleeve → a bare tape with no sleeve gets "Got the sleeve? Snap that instead", or you accept the film-level match.

### Catalog a bookshelf

Scan → point at one shelf and hold steady → it snaps by itself → pins drop in over ~10–20 s → **Review 23** → pick from 2 ambiguous → search 1 not-found → **Add 22 items**.

### Thrift store ("do I own this?")

Scan → point at a case → "You own this: VHS, Shelf B" (two short haptic taps) → next case → "Not in your library" (one long tap) → **Wishlist** from the result card, or move on. A loose cart in the bin: hold it up → it snaps → "You own this: N64, cart only, Game room › Shelf 1". Close the scanner and choose **Discard**; nothing was added.

## Copy rules

- Sentence case everywhere. No ALL-CAPS except inside the receipt, where it's the receipt's own voice.
- Buttons name the outcome with a count: **Add 11 items**, not "Submit" or "Done".
- Errors say what happened and what to do next: "Couldn't reach the catalog. Your scans are saved and will finish when you're back online."
- No exclamation marks, no apologies, no "Oops".
- A skipped row says why in plain words and offers **Put back**: Read twice, Couldn't tell where it sat, Only part of a title, Nothing in the catalog matched, Already in your library, On your wishlist, The server read this shelf differently (a row the server's shelf read left out, ADR-033), and You skipped it only for a row the person skipped (Review, #709). Skipped rows stay collapsed at the end of Review: `3 items skipped. Show them`.
