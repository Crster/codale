using System.Globalization;
using System.Text.Json;

namespace Codale.Mcp.Browser;

/// <summary>
/// The agent's virtual mouse in Codale Browser: an arrow in the session's colour that glides to each
/// target before the click and ripples when it clicks, so the user can see where the agent is working.
/// It lives in a closed shadow root on the page (pointer-events: none, topmost) and is built with the
/// DOM and CSSOM only, so a page's CSP or Trusted Types do not stop it. It is installed again lazily after
/// each navigation, fades after about two seconds of no activity, and is hidden while a screenshot is taken.
/// </summary>
internal static class VirtualCursor
{
    /// <summary>How long the arrow takes to glide to a target; the action waits for it.</summary>
    public const int GlideMs = 220;

    private const string Install = """
        (() => {
          if (window.__codaleCursor && window.__codaleCursor.host.isConnected) return window.__codaleCursor;
          const host = document.createElement('codale-cursor');
          const st = host.style;
          st.position = 'fixed'; st.left = '0'; st.top = '0'; st.width = '0'; st.height = '0';
          st.zIndex = '2147483647'; st.pointerEvents = 'none'; st.display = 'block'; st.contain = 'layout';
          const root = host.attachShadow({ mode: 'closed' });
          const ns = 'http://www.w3.org/2000/svg';
          const arrow = document.createElementNS(ns, 'svg');
          arrow.setAttribute('width', '22'); arrow.setAttribute('height', '22'); arrow.setAttribute('viewBox', '0 0 22 22');
          const path = document.createElementNS(ns, 'path');
          path.setAttribute('d', 'M2 1 L2 18 L6.5 13.8 L9.6 20.6 L12.6 19.3 L9.6 12.6 L15.6 12.6 Z');
          path.setAttribute('stroke', '#ffffff'); path.setAttribute('stroke-width', '1.4'); path.setAttribute('stroke-linejoin', 'round');
          arrow.appendChild(path);
          const a = arrow.style;
          a.position = 'fixed'; a.left = '0'; a.top = '0'; a.opacity = '0'; a.pointerEvents = 'none';
          a.filter = 'drop-shadow(0 1px 2px rgba(0,0,0,.45))';
          a.transition = 'transform __GLIDE__ms cubic-bezier(.2,.7,.3,1), opacity 300ms ease';
          root.appendChild(arrow);
          (document.documentElement || document.body).appendChild(host);
          let fade = 0, x = innerWidth / 2, y = innerHeight / 2;
          const self = {
            host,
            color: '#7c5cff',
            place(nx, ny, glide) {
              path.setAttribute('fill', self.color);
              if (!glide || a.opacity === '0') { a.transition = 'none'; a.transform = `translate(${nx - 2}px, ${ny - 1}px)`; void arrow.getBoundingClientRect(); a.transition = 'transform __GLIDE__ms cubic-bezier(.2,.7,.3,1), opacity 300ms ease'; }
              else a.transform = `translate(${nx - 2}px, ${ny - 1}px)`;
              x = nx; y = ny; a.opacity = '1'; st.display = 'block';
              clearTimeout(fade); fade = setTimeout(() => { a.opacity = '0'; }, 2000);
            },
            ripple(nx, ny) {
              const r = document.createElement('div'); const s = r.style;
              s.position = 'fixed'; s.left = (nx - 16) + 'px'; s.top = (ny - 16) + 'px'; s.width = '32px'; s.height = '32px';
              s.borderRadius = '50%'; s.border = '2px solid ' + self.color; s.background = self.color + '33';
              s.pointerEvents = 'none'; s.transform = 'scale(.3)'; s.opacity = '1';
              s.transition = 'transform 450ms ease-out, opacity 450ms ease-out';
              root.appendChild(r);
              requestAnimationFrame(() => { s.transform = 'scale(1.4)'; s.opacity = '0'; });
              setTimeout(() => r.remove(), 500);
            },
            hide() { st.display = 'none'; },
            show() { st.display = 'block'; },
          };
          window.__codaleCursor = self;
          return self;
        })()
        """;

    private static string Script(string body) =>
        "(() => { try { const c = " + Install.Replace("__GLIDE__", GlideMs.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) + "; " + body + " } catch (e) { } return true; })()";

    private static string N(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>Glides the arrow to a viewport point (and ripples when <paramref name="click"/>).</summary>
    public static string Move(double x, double y, string color, bool click) =>
        Script($"c.color = {JsonSerializer.Serialize(color)}; c.place({N(x)}, {N(y)}, true);" +
            (click ? $" setTimeout(() => c.ripple({N(x)}, {N(y)}), {GlideMs});" : ""));

    /// <summary>Hides the overlay and waits two frames so a screenshot taken next does not show it.</summary>
    public const string HideForCapture =
        "(async () => { const c = window.__codaleCursor; if (!c) return false; c.hide(); await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r))); return true; })()";

    public const string ShowAfterCapture = "(() => { const c = window.__codaleCursor; if (c) c.show(); return true; })()";
}
