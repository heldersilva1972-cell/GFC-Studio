# TV Message Board (Digital Signage) — Setup Guide

This guide explains how the new **TV Message Board** module works and how to set it up for one or more TVs—whether they are in a **different building** (via Cloudflare Tunnel) or later moved onto your **WireGuard VPN**.

---

## 1. Run the Database Script (One Time)
Run this idempotent SQL script against your `ClubMembership` database (SQL Server Express):

```text
apps/webapp/GFC.BlazorServer/Data/Migrations/ManualMigration_AddSignageTables.sql
```

This creates:
- `dbo.SignageMessages` — announcements, photo+text slides, full-screen photos, and multi-photo slideshows.
- `dbo.SignageDevices` — registered TVs, hashed device tokens, enable/revoke switch, and `LastSeenAt`.
- `dbo.SignageSettings` — branding, standby screen, themes, transitions, clock, scrolling ticker, polling interval, and optional allowed IP list override.
- Registers `/admin/signage` in `dbo.AppPages` under category `TV SIGNAGE` so access is controlled by your existing page permissions screen.

---

## 2. Grant Staff Access
1. Open the web app as an Admin and go to **Users / Workstations**.
2. Grant access to **TV Message Board** (`/admin/signage`) for any staff member who should manage messages or TVs.
3. They will see the new **TV SIGNAGE → TV Message Board** top-level sidebar menu.

---

## 3. Lock Access to Your TV Building's IP (Required)
Because the server is offsite from the TV, the app uses **two locks** on `/display`, `/api/board`, and `/signage-uploads`:
1. **Allowed IP / Subnet list** (returns `403 Forbidden` for any other IP).
2. **Per-TV secret token** (returns `401 Unauthorized` if missing, wrong, or revoked).

To allow your TV building:
1. From any phone or computer connected to the **TV building's Wi-Fi**, search **"what is my IP"** in Google and copy the IPv4 address (e.g., `72.45.123.88`).
2. In the web app, open **TV SIGNAGE → TV Message Board → Settings**.
3. Paste that IP into **Allowed IP Addresses / Subnets** with `/32` at the end (one per line), e.g.:
   ```text
   72.45.123.88/32
   127.0.0.1/32
   ```
   *(You can add multiple buildings' IPs, one per line. Changes take effect within 30 seconds—no IIS restart needed.)*
4. Click **Save Settings**.

> **Note:** `Signage:AllowedSubnets` in `appsettings.json` is the fallback baseline (currently `127.0.0.1/32` and `::1/128`). If staff edit photos from outside the TV building, add their IP to the allowlist as well so previews of uploaded images in `/signage-uploads` load.

---

## 4. Create Slides, Photo Slideshows & Preview
Open **TV SIGNAGE → TV Message Board → Messages & Slideshows**:
- **Message Slide** — modern dark card with headline, body, and accent theme (*Gold*, *Midnight Blue*, *Emerald*, *Alert Red*).
- **Photo + Message** — *Split* (side by side) or *Overlay* (full-bleed photo with dark readability scrim).
- **Full-Screen Photo** — single photo with blurred backdrop (no black bars on non-16:9 photos).
- **Photo Slideshow** — upload multiple photos into one slot to cycle smoothly between announcements.
- Use the **Up/Down arrows** to reorder, the **Eye** button to toggle on/off, and **Start/End dates** to auto-schedule and auto-expire.
- Every edit updates the **Live 16:9 TV Preview** immediately. Click **Preview Full Slideshow** at the top to watch the rotating deck before it goes live.

---

## 5. Add One or More TVs
Open the **TVs** tab:
1. Enter a name (e.g., `Main Bar TV`, `Lobby TV`) and optional location note.
2. Confirm **Server Address for Link** (default: `https://gfc.lovanow.com` for offsite TVs through Cloudflare Tunnel).
3. Click **Create TV & Generate Secret Link**.
4. **Copy the link immediately** — plaintext tokens are never stored in the database and the full link is shown only once.
5. Open that exact link on the TV's browser (or HDMI streaming stick / mini-PC) and bookmark it as the home page.
6. Within ~30–60 seconds, click **Refresh** in the **TVs** tab — the TV should show **Online**.

To retire a TV instantly without affecting other TVs, click **Revoke**.

---

## 6. Recommended TV / Kiosk Browser Settings
- Turn **off** Sleep Timer, Auto Power Off, Eco Mode, and Screensaver.
- If a Smart TV's built-in browser feels sluggish, shows an address bar, or sleeps aggressively, plug in a **Fire TV Stick**, **Google TV stick**, or **mini-PC** running Chrome/Edge in fullscreen kiosk mode.
- If Wi-Fi drops or the server restarts, `/display` **does not** show an error screen—it keeps cycling the last successfully loaded slides and silently reconnects on the next poll interval.

---

## 7. Optional Extra Security Layers

### A. Cloudflare WAF Rule (Optional Bonus for Offsite TVs)
No Cloudflare changes are required to launch. If you want unwanted traffic blocked at Cloudflare's edge before it ever hits your server:
1. Open Cloudflare Dashboard → **Security → WAF → Custom rules → Create rule**.
2. Match when **URI Path** starts with `/display`, `/api/board`, or `/signage-uploads/` **AND** **IP Source Address** is **not in** your TV building's public IP(s).
3. Action: **Block**.

### B. Switching to WireGuard VPN / Strict LAN-Only Mode Later
If you later connect the TV building over your **WireGuard VPN**:
1. In `appsettings.json`, set:
   ```json
   "TrustCloudflareHeaders": false,
   "DisplayBaseUrl": "http://<your-wireguard-server-ip>"
   ```
2. Set **Allowed IP Addresses / Subnets** to your exact WireGuard/LAN subnet (e.g., `10.8.0.0/24` and `127.0.0.1/32`).
3. With `TrustCloudflareHeaders: false`, the middleware automatically rejects **any** request carrying `CF-Connecting-IP`, `CF-Ray`, `X-Forwarded-For`, `X-Forwarded-Host`, `X-Forwarded-Proto`, or `Forwarded` headers with `403 Forbidden`.

### C. IIS IP Address and Domain Restrictions (For LAN / Direct IIS Mode)
If you ever host direct LAN-only access on IIS:
1. Install **IP and Domain Restrictions** under *Server Manager → Web Server → Security*.
2. In IIS Manager, select the site → switch to the `/display`, `/api/board`, and `/signage-uploads` paths (or configure via `<location>` in `web.config`).
3. Click **Edit Feature Settings…** → set *Access for unspecified clients* to **Deny** (403).
4. Add **Allow** entries for your exact building subnet / VPN subnet and `127.0.0.1`.

---

## 8. Quick Troubleshooting
- **TV shows `403 Forbidden`:** The TV building's public IP is missing or changed by the ISP. Recheck "what is my IP" from that building and update it in **Settings**.
- **TV shows `401 Unauthorized`:** The bookmark URL is missing/cut off, or the TV was revoked. Create a new TV entry and bookmark the new link.
- **Standby screen appears instead of messages:** Confirm at least one slide is toggled **Active** and its Start/End dates include today.
- **Uploaded photo doesn't show on preview:** If you're logged in from a different IP than the TV building, add your current IP to the allowlist in **Settings** (because `/signage-uploads` is also protected by the IP guard).
