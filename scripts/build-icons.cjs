// From the repository root:
// npm install --prefix target/icons --no-audit --no-fund --ignore-scripts @resvg/resvg-js@2.6.2
// node scripts/build-icons.cjs
// No icon build dependency is needed for a normal Windows or Android build.
const { readFileSync, writeFileSync } = require('node:fs');
const { resolve } = require('node:path');
const { Resvg } = require(resolve(process.argv[2] || 'target/icons', 'node_modules/@resvg/resvg-js'));
const svg = readFileSync('assets/Scheduler.svg', 'utf8');

const sizes = [16, 20, 24, 28, 32, 40, 48, 56, 64, 72, 80, 96, 112, 128, 160, 192, 224, 256];
const directory = Buffer.alloc(6 + 16 * sizes.length);
directory.writeUInt16LE(1, 2);
directory.writeUInt16LE(sizes.length, 4);
let offset = directory.length;
const frames = sizes.map((size, i) => {
    const renderer = new Resvg(svg, { fitTo: { mode: 'width', value: size }, font: { loadSystemFonts: false } });
    const frame = renderer.render().asPng();
    const ptr = 6 + 16 * i;
    directory[ptr] = directory[ptr + 1] = size & 255;
    directory.writeUInt16LE(1, ptr + 4);
    directory.writeUInt16LE(32, ptr + 6);
    directory.writeUInt32LE(frame.length, ptr + 8);
    directory.writeUInt32LE(offset, ptr + 12);
    offset += frame.length;
    return frame;
});

// Preserve the vector on Android. This converter is deliberately specific to
// the supplied calendar SVG: one inverse mask, rounded rectangles, circles and paths.
function shapes(section) {
    return Array.from(section.matchAll(/<(rect|circle|path)\s+([^>]*?)\s*\/>/g), ([, tag, attributes]) =>
        ({ tag, ...Object.fromEntries(Array.from(attributes.matchAll(/([\w-]+)="([^"]*)"/g), m => [m[1], m[2]])) }));
}
function geometry(shape) {
    if (shape.tag === 'path') return shape.d;
    if (shape.tag === 'circle') {
        const x = +shape.cx, r = +shape.r;
        return 'M' + (x-r) + ',' + shape.cy + 'a' + r + ',' + r + ' 0 1 1 ' + 2*r + ',0a' + r + ',' + r + ' 0 1 1 ' + -2*r + ',0Z';
    }
    const x = +shape.x, y = +shape.y, r = +shape.rx, w = +shape.width, h = +shape.height;
    const arc = 'a' + r + ',' + r + ' 0 0 1 ';
    return 'M' + (x+r) + ',' + y + 'H' + (x+w-r) + arc + r + ',' + r +
        'V' + (y+h-r) + arc + -r + ',' + r + 'H' + (x+r) + arc + -r + ',' + -r +
        'V' + (y+r) + arc + r + ',' + -r + 'Z';
}
function vectorPath(shape, indent) {
    const fill = shape.fill === 'none' ? '#00000000' : shape.fill;
    let style = 'android:fillColor="' + fill + '"';
    if (shape.stroke) style += ' android:strokeColor="' + shape.stroke + '" android:strokeWidth="' + shape['stroke-width'] + '"';
    if (shape['stroke-linecap']) style += ' android:strokeLineCap="' + shape['stroke-linecap'] + '"';
    if (shape['stroke-linejoin']) style += ' android:strokeLineJoin="' + shape['stroke-linejoin'] + '"';
    return indent + '<path ' + style + ' android:pathData="' + geometry(shape) + '" />';
}
const mask = shapes(svg.split('<mask ')[1].split('</mask>')[0]);
const calendar = shapes(svg.split('<g mask="url(#calendar-cutout)">')[1].split('</g>')[0]);
const top = shapes(svg.split('</g>')[1]);
if (mask.length !== 4 || mask[0].fill !== '#FFFFFF' || mask.slice(1).some(item => item.fill !== '#000000')
    || calendar.length !== 7 || top.length !== 4 || !svg.includes('viewBox="0 0 512 512"'))
    throw new Error('Update Android SVG conversion to match the new design.');
// Opposite winding for the silhouette and its three holes also works with nonzero fill.
const clip = 'M0,0V512H512V0Z' + mask.slice(1).map(geometry).join('');
// Android's themed icons use only alpha. Keep the same silhouette and convert
// the white check's round stroke into a transparent hole for the system tint.
const check = top[3];
const [x1,y1,x2,y2,x3,y3] = check.d.match(/\d+/g).map(Number);
if (x2-x1 !== y2-y1 || x3-x2 !== y2-y3) throw Error('Expected a 45 degree check mark');
const r = Number(check['stroke-width']) / 2, d = r / Math.SQRT2;
const point = (x, y) => x.toFixed(3) + ',' + y.toFixed(3);
const turn = 'A' + r + ',' + r + ' 0 0 1 ';
const hole = 'M0,0V512H512V0Z M' + point(x1+d,y1-d) + 'L' + point(x2,y2-2*d) +
    'L' + point(x3-d,y3-d) + turn + point(x3+d,y3+d) + 'L' + point(x2+d,y2+d) +
    turn + point(x2-d,y2+d) + 'L' + point(x1-d,y1+d) + turn + point(x1+d,y1-d) + 'Z';
function tint(shape, alpha, indent = '                    ') {
    const stroke = shape.stroke ? ' android:strokeColor="#FFFFFF" android:strokeWidth="' + shape['stroke-width'] + '"' : '';
    return indent + '<path android:fillColor="#FFFFFF" android:fillAlpha="' + alpha + '"' +
        stroke + ' android:pathData="' + geometry(shape) + '" />';
}
const xml = [
    '<?xml version="1.0" encoding="utf-8"?>',
    '<!-- Generated from assets/Scheduler.svg by scripts/build-icons.cjs. -->',
    '<adaptive-icon xmlns:android="http://schemas.android.com/apk/res/android">',
    '    <background android:drawable="@android:color/white" />',
    '    <foreground>',
    '        <vector android:width="108dp" android:height="108dp" android:viewportWidth="512" android:viewportHeight="512">',
    '            <group android:pivotX="256" android:pivotY="256" android:scaleX="0.54" android:scaleY="0.54">',
    '                <group>',
    '                    <clip-path android:fillType="evenOdd" android:pathData="' + clip + '" />',
    ...calendar.map(shape => vectorPath(shape, '                    ')),
    '                </group>',
    ...top.map(shape => vectorPath(shape, '                ')),
    '            </group>',
    '        </vector>',
    '    </foreground>',
    '    <monochrome>',
    '        <vector android:width="108dp" android:height="108dp" android:viewportWidth="512" android:viewportHeight="512">',
    '            <group android:pivotX="256" android:pivotY="256" android:scaleX="0.54" android:scaleY="0.54">',
    '                <group>',
    '                    <clip-path android:fillType="evenOdd" android:pathData="' + clip + '" />',
    ...calendar.map((shape, index) => tint(shape, [0, 1, 0.9, 0.35, 0.35, 0.85, 0.6][index])),
    '                </group>',
    ...top.slice(0, 2).map(shape => tint(shape, 1, '                ')),
    '                <group>',
    '                    <clip-path android:fillType="evenOdd" android:pathData="' + hole + '" />',
    tint(top[2], 1),
    '                </group>',
    '            </group>',
    '        </vector>',
    '    </monochrome>',
    '</adaptive-icon>', ''
].join('\n');
if (/NaN|undefined/.test(xml)) throw new Error('Invalid Android path');
writeFileSync('apps/windows/Scheduler.App/Assets/AppIcon.ico', Buffer.concat([directory, ...frames]));
writeFileSync('apps/android/app/src/main/res/drawable/ic_launcher.xml', xml);
