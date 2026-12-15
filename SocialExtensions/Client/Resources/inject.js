// Social Extensions: injected into the CVR large menu (CVRTest/index.html).
// - Profile banners covering the left sidebar of #user-detail and #our-user-detail, fading out downwards
// - "Report Banner" in the user toolbar (with the game's own modal for the reason),
//   "Upload Banner" / "Remove Banner" in the own-profile toolbar
// - Friend status colours (AutoAccept invite mode) + grey offline dots
// All data arrives through engine events with plain arguments; nothing is ever eval'd.
(function () {
    if (window.__sxInjected) return;
    window.__sxInjected = true;

    var STATUS_CLASSES = ['sx-st-ask', 'sx-st-all', 'sx-st-select', 'sx-st-dnd', 'sx-st-away'];
    var STATUS_LABEL = { ask: 'Online (asks before accepting invites)', all: 'Online (accepting invites)',
        select: 'Online (accepting invites from some friends)', dnd: 'Do Not Disturb', away: 'Away' };
    var REASONS = [
        ['sexual', 'Sexual / NSFW'], ['violence', 'Violence / gore'], ['hate', 'Hate / slurs'],
        ['harassment', 'Harassment'], ['personal_info', 'Personal information'], ['impersonation', 'Impersonation'],
        ['spam', 'Spam / advertising'], ['other', 'Other']
    ];
    var URL_OK = /^https?:\/\/[^\s"'()\\<>]+$/;

    var statuses = {};      // userId -> ask | all | select | dnd | away (mutual friends only)
    var decorations = {};   // userId -> { url, imageId, canReport }
    var current = {};       // pageId -> userId currently shown
    var self = { connected: false, canUpload: false, hasBanner: false, message: '' };

    function log(e) { try { console.error('[SocialExtensions] ' + e); } catch (_) { } }

    // ---------------- Styles ----------------

    function injectStyle() {
        if (document.getElementById('sx-style')) return;
        var css =
            // Banner host = the whole left sidebar. Only a stacking context is added (z-index), so the game's own
            // positioning is untouched; the banner (z-index -1) sits behind everything in the sidebar.
            '.sx-banner-host{z-index:0;}' +
            '.sx-banner{position:absolute;top:0;bottom:0;left:0;right:0;z-index:-1;border-radius:0.15em;' +
            'background-size:cover;background-position:center top;background-repeat:no-repeat;display:none;}' +
            '.sx-banner.sx-on{display:block;}' +
            // Fade: image at the top, blending into the menu background further down.
            '.sx-banner-shade{position:absolute;top:0;bottom:0;left:0;right:0;border-radius:0.15em;' +
            'background:linear-gradient(to bottom, rgba(34,34,34,0) 0%, rgba(34,34,34,0.25) 30%, rgba(34,34,34,0.8) 60%, rgba(34,34,34,1) 85%);}' +
            '.sx-has-banner h3,.sx-has-banner .cell-value{text-shadow:0 0 0.25em #000, 0 0 0.5em #000;}' +
            // The user toolbar gets an 11th button, so all of them share the width evenly (game: 10% each).
            '#user-detail .user-toolbar .toolbar-btn{width:9.090909%;}' +
            // Two-line labels ("Request Invite", "Report Banner", "Edit Pronouns"...) overflow the game's
            // top-aligned buttons. Centre icon + label vertically instead, so one- and two-line buttons both
            // look balanced, with a slightly smaller icon so two lines fit.
            '#user-detail .user-toolbar .toolbar-btn,#our-user-detail .group-toolbar .toolbar-btn{' +
            'display:flex;flex-direction:column;align-items:center;justify-content:center;line-height:1.1;}' +
            '#user-detail .user-toolbar .toolbar-btn>img,#our-user-detail .group-toolbar .toolbar-btn>img{' +
            'width:45%;height:45%;margin:0 0 4% 0;flex-shrink:0;}' +
            '#sx-report-modal .sx-reasons{display:flex;flex-direction:column;width:100%;}' +
            '#sx-report-modal p{text-align:center;}' +
            // Player lists (instance details, profile activity): banner behind each row, cropped to the row,
            // darkest behind the avatar and name and fading out to the right so the banner shows through.
            '.sx-row-host{position:relative;z-index:0;}' +
            '.sx-row-banner{position:absolute;top:0;bottom:0.5em;left:0;right:0;z-index:-1;border-radius:0.25em;' +
            'background-size:cover;background-position:center 30%;background-repeat:no-repeat;display:none;}' +
            '.sx-row-banner.sx-on{display:block;}' +
            '.sx-row-banner-shade{position:absolute;top:0;bottom:0;left:0;right:0;border-radius:0.25em;' +
            'background:linear-gradient(to right, rgba(34,34,34,0.92) 0%, rgba(34,34,34,0.7) 35%, rgba(34,34,34,0.25) 75%, rgba(34,34,34,0.1) 100%);}' +
            '.sx-row-has-banner .instancePlayerName{text-shadow:0 0 0.25em #000, 0 0 0.5em #000;}' +
            // Welcome popup: wider than the game's 30% modals and slightly smaller text, so it all fits without
            // scrolling (the menu doesn't scroll inside modals).
            '#sx-welcome-modal{width:55%;}' +
            '#sx-welcome-modal .sx-welcome-body{text-align:left;width:100%;padding:0 0.75em;box-sizing:border-box;font-size:0.9em;}' +
            '#sx-welcome-modal .sx-welcome-body p{margin:0.3em 0;text-align:left;}' +
            '#sx-welcome-modal .sx-welcome-body h4{margin:0.7em 0 0.15em 0;}' +
            // Status colours, only when enabled. Offline: grey instead of red.
            'body.sx-colors .friend .online-state.offline{background:#6e6e6e;}' +
            'body.sx-colors #user-detail .online-state.offline{background:#3d3d3d;}' +
            'body.sx-colors .friend .online-state.online.sx-st-ask,body.sx-colors #user-detail .online-state.online.sx-st-ask{background:#00cc00;}' +
            'body.sx-colors .friend .online-state.online.sx-st-all,body.sx-colors #user-detail .online-state.online.sx-st-all{background:#00c8d7;}' +
            'body.sx-colors .friend .online-state.online.sx-st-select,body.sx-colors #user-detail .online-state.online.sx-st-select{background:#00cc00;}' +
            'body.sx-colors .friend .online-state.online.sx-st-dnd,body.sx-colors #user-detail .online-state.online.sx-st-dnd{background:#cc0000;}' +
            'body.sx-colors .friend .online-state.online.sx-st-away,body.sx-colors #user-detail .online-state.online.sx-st-away{background:#f2c200;}';
        var s = document.createElement('style');
        s.id = 'sx-style';
        s.textContent = css;
        document.head.appendChild(s);
    }

    // ---------------- Banners ----------------

    function hostFor(pageId) {
        var sidebar = document.querySelector('#' + pageId + ' .user-sidebar');
        if (!sidebar) return null;
        if (!sidebar.querySelector('.sx-banner')) {
            sidebar.classList.add('sx-banner-host');
            var banner = document.createElement('div');
            banner.className = 'sx-banner';
            var shade = document.createElement('div');
            shade.className = 'sx-banner-shade';
            banner.appendChild(shade);
            sidebar.insertBefore(banner, sidebar.firstChild);
        }
        return sidebar;
    }

    // ---------------- Menu colour ----------------
    // The fades blend into whatever colour is actually rendered behind them, so they match any menu colour the
    // player picked. The sidebar has no background of its own, so walk up to the first ancestor that does.
    var FALLBACK_RGB = [34, 34, 34];

    function parseColor(c) {
        if (!c) return null;
        c = String(c).trim();
        var m = /^#([0-9a-f]{6})([0-9a-f]{2})?$/i.exec(c);
        if (m) {
            var n = parseInt(m[1], 16);
            return { rgb: [(n >> 16) & 255, (n >> 8) & 255, n & 255], a: m[2] ? parseInt(m[2], 16) / 255 : 1 };
        }
        m = /^rgba?\(\s*([\d.]+)[\s,]+([\d.]+)[\s,]+([\d.]+)(?:[\s,\/]+([\d.]+%?))?\s*\)$/i.exec(c);
        if (!m) return null;
        var a = 1;
        if (m[4] !== undefined) a = m[4].charAt(m[4].length - 1) === '%' ? parseFloat(m[4]) / 100 : parseFloat(m[4]);
        return { rgb: [Math.round(+m[1]), Math.round(+m[2]), Math.round(+m[3])], a: a };
    }

    function menuColorBehind(el) {
        try {
            for (var n = el; n && n.nodeType === 1; n = n.parentElement) {
                var c = parseColor(window.getComputedStyle(n).backgroundColor);
                if (c && c.a > 0.05) return c.rgb;
            }
            var root = parseColor(window.getComputedStyle(document.documentElement).getPropertyValue('--menu-primary'));
            if (root) return root.rgb;
        } catch (e) { log(e); }
        return FALLBACK_RGB;
    }

    function fade(rgb, direction, stops) {
        var base = 'rgba(' + rgb[0] + ',' + rgb[1] + ',' + rgb[2] + ',';
        var parts = [];
        for (var i = 0; i < stops.length; i++) parts.push(base + stops[i][0] + ') ' + stops[i][1] + '%');
        return 'linear-gradient(' + direction + ', ' + parts.join(', ') + ')';
    }

    function shadeBanner(host) {
        var shade = host.querySelector('.sx-banner-shade');
        if (shade) shade.style.background = fade(menuColorBehind(host.parentElement), 'to bottom',
            [[0, 0], [0.25, 30], [0.8, 60], [1, 85]]);
    }

    function applyBanner(pageId) {
        var host = hostFor(pageId);
        if (!host) return;
        var userId = current[pageId];
        var d = userId ? decorations[userId] : null;
        var banner = host.querySelector('.sx-banner');
        if (d && d.url && URL_OK.test(d.url)) {
            banner.style.backgroundImage = 'url("' + d.url + '")';
            shadeBanner(host);
            banner.classList.add('sx-on');
            host.classList.add('sx-has-banner');
        } else {
            banner.style.backgroundImage = '';
            banner.classList.remove('sx-on');
            host.classList.remove('sx-has-banner');
        }
        if (pageId === 'user-detail') renderReportButton();
    }

    // ---------------- Toolbar buttons (same markup as the game's own) ----------------

    function toolbarButton(cls, icon, label, tooltip, onClick) {
        var btn = document.createElement('div');
        btn.className = 'toolbar-btn button disabled ' + cls;
        var img = document.createElement('img');
        img.setAttribute('src', icon);
        btn.appendChild(img);
        btn.appendChild(document.createTextNode(label));
        setTooltip(btn, tooltip);
        btn.addEventListener('click', function () {
            if (!btn.classList.contains('disabled')) onClick();
        });
        return btn;
    }

    // Like the game: the tooltip lives on the button's icon.
    function setTooltip(btn, text) {
        var img = btn.querySelector('img');
        if (text) img.setAttribute('data-tooltip', text); else img.removeAttribute('data-tooltip');
    }

    function setEnabled(btn, on) {
        if (on) btn.classList.remove('disabled'); else btn.classList.add('disabled');
    }

    // ---------------- Report Banner (other people's profiles) ----------------

    var names = {};          // userId -> display name, for the report dialog
    var reportTarget = null; // { imageId, name } captured when the dialog opens

    function buildReportUi() {
        var toolbar = document.querySelector('#user-detail .user-toolbar');
        if (!toolbar || toolbar.querySelector('.sx-report-banner-btn')) return;
        toolbar.appendChild(toolbarButton('sx-report-banner-btn', 'gfx/report.svg', 'Report Banner',
            'This user has no profile banner', openReportModal));

        var container = document.querySelector('.modal-container');
        if (!container || document.getElementById('sx-report-modal')) return;
        var modal = document.createElement('div');
        modal.id = 'sx-report-modal';
        modal.className = 'modal-base hidden';
        var title = document.createElement('h3');
        title.textContent = 'Report Banner';
        var text = document.createElement('p');
        text.className = 'sx-report-text';
        var list = document.createElement('div');
        list.className = 'sx-reasons';
        REASONS.forEach(function (r) {
            var b = document.createElement('div');
            b.className = 'modal-button button';
            b.textContent = r[1];
            b.addEventListener('click', function () {
                if (reportTarget) engine.trigger('SXReportImage', reportTarget.imageId, r[0]);
                reportTarget = null;
                modalClose('sx-report-modal');
            });
            list.appendChild(b);
        });
        var root = document.createElement('div');
        root.className = 'modal-button-root';
        var cancel = document.createElement('div');
        cancel.className = 'modal-button button';
        cancel.textContent = 'Cancel';
        cancel.addEventListener('click', function () { reportTarget = null; modalClose('sx-report-modal'); });
        root.appendChild(cancel);
        modal.appendChild(title);
        modal.appendChild(text);
        modal.appendChild(list);
        modal.appendChild(root);
        container.appendChild(modal);
    }

    // ---------------- One-time welcome popup ----------------

    var welcomeOpen = false;

    function buildWelcomeUi() {
        var container = document.querySelector('.modal-container');
        if (!container || document.getElementById('sx-welcome-modal')) return !!container;
        var modal = document.createElement('div');
        modal.id = 'sx-welcome-modal';
        modal.className = 'modal-base hidden';
        var title = document.createElement('h3');
        title.className = 'sx-welcome-title';
        var body = document.createElement('div');
        body.className = 'sx-welcome-body';
        var root = document.createElement('div');
        root.className = 'modal-button-root';
        var ok = document.createElement('div');
        ok.className = 'modal-button button';
        ok.textContent = 'Got it';
        ok.addEventListener('click', function () {
            welcomeOpen = false;
            modalClose('sx-welcome-modal');
            engine.trigger('SXWelcomeSeen');
        });
        root.appendChild(ok);
        modal.appendChild(title);
        modal.appendChild(body);
        modal.appendChild(root);
        container.appendChild(modal);
        return true;
    }

    function showWelcome(data) {
        if (welcomeOpen || !buildWelcomeUi()) return;
        document.querySelector('#sx-welcome-modal .sx-welcome-title').textContent = String(data.title || 'Social Extensions');
        var body = document.querySelector('#sx-welcome-modal .sx-welcome-body');
        while (body.firstChild) body.removeChild(body.firstChild);
        (data.lines || []).forEach(function (l) {
            var el = document.createElement(l.h ? 'h4' : 'p');
            el.textContent = String(l.text || ''); // text only, never HTML
            body.appendChild(el);
        });
        body.scrollTop = 0;
        welcomeOpen = true;
        modalShow('sx-welcome-modal');
    }

    function openReportModal() {
        var userId = current['user-detail'];
        var d = userId ? decorations[userId] : null;
        if (!d || !d.url || !d.canReport || !d.imageId) return;
        reportTarget = { imageId: d.imageId };
        var who = names[userId] || 'this user';
        document.querySelector('#sx-report-modal .sx-report-text').textContent =
            'Why are you reporting ' + who + "'s banner? Reports go to the Social Extensions moderators.";
        modalShow('sx-report-modal');
    }

    function renderReportButton() {
        var btn = document.querySelector('#user-detail .sx-report-banner-btn');
        if (!btn) return;
        var userId = current['user-detail'];
        var d = userId ? decorations[userId] : null;
        var can = !!(d && d.url && d.canReport && d.imageId);
        setEnabled(btn, can);
        setTooltip(btn, can ? 'Report this banner to the Social Extensions moderators' : 'This user has no profile banner');
    }

    // ---------------- Upload / Remove Banner (own profile) ----------------

    function buildSelfControls() {
        var toolbar = document.querySelector('#our-user-detail .group-toolbar');
        if (!toolbar || toolbar.querySelector('.sx-upload-banner-btn')) return;
        var upload = toolbarButton('sx-upload-banner-btn', 'gfx/image.svg', 'Upload Banner', '',
            function () { engine.trigger('SXStartBannerUpload'); });
        var remove = toolbarButton('sx-remove-banner-btn', 'gfx/remove.svg', 'Remove Banner', '',
            function () { engine.trigger('SXRemoveBanner'); });
        // Right after the game's "Upload Pic" button.
        var after = null, btns = toolbar.querySelectorAll('.toolbar-btn');
        for (var i = 0; i < btns.length; i++) {
            if ((btns[i].getAttribute('onclick') || '').indexOf('ChangeProfilePic') !== -1) { after = btns[i]; break; }
        }
        var ref = after ? after.nextSibling : null;
        toolbar.insertBefore(upload, ref);
        toolbar.insertBefore(remove, ref);
        renderSelfControls();
    }

    function renderSelfControls() {
        var up = document.querySelector('#our-user-detail .sx-upload-banner-btn');
        var rm = document.querySelector('#our-user-detail .sx-remove-banner-btn');
        if (!up || !rm) return;
        var canUp = !!(self.connected && self.canUpload), canRm = !!(self.connected && self.hasBanner);
        setEnabled(up, canUp);
        setEnabled(rm, canRm);
        // The tooltip explains why a button is unavailable, like the game does for Join.
        setTooltip(up, self.message || (canUp ? 'Upload a profile banner (PNG or JPG)' : 'Social Extensions is not connected'));
        setTooltip(rm, canRm ? 'Remove your profile banner' : 'You have no profile banner');
    }

    // ---------------- Status colours ----------------

    function paintDot(dot, userId) {
        if (!dot) return;
        for (var i = 0; i < STATUS_CLASSES.length; i++) dot.classList.remove(STATUS_CLASSES[i]);
        // Only for online friends, and only while the feature is on: an offline dot never shows a status.
        var enabled = document.body.classList.contains('sx-colors') && dot.classList.contains('online');
        var s = enabled && userId ? statuses[userId] : null;
        if (s && STATUS_LABEL[s]) {
            dot.classList.add('sx-st-' + s);
            dot.setAttribute('data-tooltip', STATUS_LABEL[s]);
        } else if (dot.hasAttribute('data-sx-tip')) {
            dot.removeAttribute('data-tooltip');
        }
        if (s) dot.setAttribute('data-sx-tip', '1'); else dot.removeAttribute('data-sx-tip');
    }

    function paintRow(row) {
        if (!row || !row.id || row.id.indexOf('frnd_') !== 0) return;
        paintDot(row.querySelector('.online-state'), row.id.substring(5));
    }

    function paintAllFriends() {
        var rows = document.querySelectorAll('#friends .friend');
        for (var i = 0; i < rows.length; i++) paintRow(rows[i]);
    }

    function paintDetail() {
        paintDot(document.querySelector('#user-detail .online-state'), current['user-detail']);
    }

    // ---------------- Wrapping the menu's own functions ----------------

    function wrap(name, after) {
        var orig = window[name];
        if (typeof orig !== 'function' || orig.__sxWrapped) return;
        var w = function () {
            var result = orig.apply(this, arguments);
            try { after(arguments, result); } catch (e) { log(name + ': ' + e); }
            return result;
        };
        w.__sxWrapped = true;
        window[name] = w;
    }

    wrap('loadUserDetails', function (args) {
        var data = args[0], isLocal = !!args[2];
        if (!data || !data.UserId) return;
        var page = isLocal ? 'our-user-detail' : 'user-detail';
        current[page] = String(data.UserId);
        if (data.UserName) names[String(data.UserId)] = String(data.UserName);
        applyBanner(page); // instantly clears the previous person's banner (or shows a cached one)
        if (!isLocal) paintDetail();
        engine.trigger('SXRequestDecorations', String(data.UserId), isLocal);
    });
    // ---------------- Player lists ----------------
    // DISABLED for now: cropping the profile banner to a row doesn't frame well. Kept as the skeleton for a
    // separate row image later (its own upload, sized for the row). Flip to true to turn the current version on;
    // the C# side (SXRequestListDecorations / Decorations.GetMany) stays wired and idle until then.
    var LIST_BANNERS_ENABLED = false;

    var GUID_RE = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;
    var LIST_ROWS = '.content-instance-players .instancePlayer, .player-instance-players .instancePlayer';

    function applyRowBanner(row) {
        var d = decorations[row.getAttribute('data-sx-uid')];
        var banner = row.querySelector('.sx-row-banner');
        if (!banner) return;
        if (d && d.url && URL_OK.test(d.url)) {
            banner.style.backgroundImage = 'url("' + d.url + '")';
            var rowShade = banner.querySelector('.sx-row-banner-shade');
            if (rowShade) rowShade.style.background = fade(menuColorBehind(row.parentElement), 'to right',
                [[0.92, 0], [0.7, 35], [0.25, 75], [0.1, 100]]);
            banner.classList.add('sx-on');
            row.classList.add('sx-row-has-banner');
        } else {
            banner.style.backgroundImage = '';
            banner.classList.remove('sx-on');
            row.classList.remove('sx-row-has-banner');
        }
    }

    // The game builds rows as <div class="instancePlayer" onclick="getUserDetails('<id>');">.
    function decoratePlayerLists() {
        var rows = document.querySelectorAll(LIST_ROWS), ids = [];
        for (var i = 0; i < rows.length; i++) {
            var row = rows[i];
            var m = /getUserDetails\('([^']+)'\)/.exec(row.getAttribute('onclick') || '');
            if (!m || !GUID_RE.test(m[1])) continue;
            row.setAttribute('data-sx-uid', m[1]);
            if (!row.querySelector('.sx-row-banner')) {
                row.classList.add('sx-row-host');
                var banner = document.createElement('div');
                banner.className = 'sx-row-banner';
                var shade = document.createElement('div');
                shade.className = 'sx-row-banner-shade';
                banner.appendChild(shade);
                row.insertBefore(banner, row.firstChild);
            }
            applyRowBanner(row); // cached ones show instantly
            ids.push(m[1]);
        }
        if (ids.length) engine.trigger('SXRequestListDecorations', JSON.stringify(ids));
    }

    function paintRowsFor(userId) {
        if (!GUID_RE.test(userId)) return;
        var rows = document.querySelectorAll('[data-sx-uid="' + userId + '"]');
        for (var i = 0; i < rows.length; i++) applyRowBanner(rows[i]);
    }

    if (LIST_BANNERS_ENABLED) {
        wrap('loadInstanceDetail', function () { decoratePlayerLists(); });
        wrap('updateUserDetailsActivity', function () { decoratePlayerLists(); });
    }

    wrap('createFriendElement', function (args, row) { paintRow(row); });
    wrap('UpdateFriend', function (args) {
        if (args[0] && args[0].UserId) paintRow(document.getElementById('frnd_' + args[0].UserId));
    });
    wrap('updateUsersOnline', function () { paintAllFriends(); paintDetail(); });

    // ---------------- Events from C# ----------------

    engine.on('SXConfig', function (colors) {
        if (colors) document.body.classList.add('sx-colors'); else document.body.classList.remove('sx-colors');
        paintAllFriends();
        paintDetail();
    });

    engine.on('SXStatuses', function (json) {
        try { statuses = JSON.parse(json) || {}; } catch (e) { statuses = {}; }
        paintAllFriends();
        paintDetail();
    });

    engine.on('SXDecoration', function (userId, url, imageId, canReport) {
        userId = String(userId);
        decorations[userId] = { url: url ? String(url) : '', imageId: imageId ? String(imageId) : '', canReport: !!canReport };
        if (current['user-detail'] === userId) applyBanner('user-detail');
        if (current['our-user-detail'] === userId) applyBanner('our-user-detail');
        if (LIST_BANNERS_ENABLED) paintRowsFor(userId);
    });

    engine.on('SXWelcome', function (json) {
        try { showWelcome(JSON.parse(json) || {}); } catch (e) { log(e); }
    });

    engine.on('SXSelfState', function (json) {
        try { self = JSON.parse(json) || self; } catch (e) { }
        renderSelfControls();
    });

    try {
        injectStyle();
        hostFor('user-detail');
        hostFor('our-user-detail');
        buildReportUi();
        buildSelfControls();
        paintAllFriends();
    } catch (e) { log(e); }

    engine.trigger('SXRequestState');
})();
