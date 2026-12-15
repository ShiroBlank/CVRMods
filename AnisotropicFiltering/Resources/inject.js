// Injected into the main menu (CVRTest/index.html) by the AnisotropicFiltering mod.
// Adds two dropdowns to Settings > Graphics, right after "Mirror Anti-Aliasing".
// Placeholders __ANISO_MODE__ / __ANISO_LEVEL__ are replaced from C# before injection.
(function () {
    try {
        if (document.getElementById('AnisoModMode')) return; // already injected

        var category = document.getElementById('settings-graphics');
        if (!category) return;
        var container = category.querySelector('.settings-background');
        if (!container) return;

        function makeRow(id, caption, tooltip, options, current) {
            var row = document.createElement('div');
            row.className = 'row-wrapper';
            row.innerHTML =
                '<div class="option-caption" data-tooltip="' + tooltip + '">' + caption + '</div>' +
                '<div class="option-input">' +
                    '<div id="' + id + '" class="inp_dropdown" data-options="' + options + '"' +
                    ' data-current="' + current + '" data-saveOnChange="true"></div>' +
                '</div>';
            return row;
        }

        function makeDivider() {
            var d = document.createElement('div');
            d.className = 'row-divider';
            return d;
        }

        var modeRow = makeRow('AnisoModMode', 'Anisotropic Filtering',
            'Sharpens textures seen at shallow angles (floors, roads, walls)&#10;' +
            'Off: disabled for every texture&#10;' +
            'Per Texture: only textures whose creator enabled it&#10;' +
            'Forced On: every texture, at the level below',
            '0:Off,1:Per Texture,2:Forced On', '__ANISO_MODE__');

        var levelRow = makeRow('AnisoModLevel', 'Anisotropic Filtering Level',
            'Forced On: the level every texture uses&#10;' +
            'Per Texture: the highest level a texture may use&#10;' +
            'Higher is sharper at a small GPU cost',
            '2:2x,4:4x,8:8x,16:16x', '__ANISO_LEVEL__');

        // Anchor: the row after "Mirror Anti-Aliasing" (falls back to the end of the list).
        var anchor = null;
        var mirrorAA = document.getElementById('MirrorMsaaLevel');
        if (mirrorAA && mirrorAA.parentNode && mirrorAA.parentNode.parentNode) {
            var mirrorRow = mirrorAA.parentNode.parentNode;
            anchor = mirrorRow.nextElementSibling; // its row-divider
            if (anchor && anchor.classList.contains('row-divider')) anchor = anchor.nextElementSibling;
        }

        var nodes = [modeRow, makeDivider(), levelRow, makeDivider()];
        for (var i = 0; i < nodes.length; i++) {
            if (anchor) container.insertBefore(nodes[i], anchor);
            else container.appendChild(nodes[i]);
        }

        // Turn the placeholder divs into real menu dropdowns and register them like the game does,
        // so saves go through CVRAppCallSaveSetting and updateGameSettingsValue() can update them.
        settings[settings.length] = new inp_dropdown(document.getElementById('AnisoModMode'));
        settings[settings.length] = new inp_dropdown(document.getElementById('AnisoModLevel'));
    } catch (e) {
        console.error('[AnisotropicFiltering] menu injection failed: ' + e);
    }
})();
