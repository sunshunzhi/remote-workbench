const fs = require('node:fs');
const path = require('node:path');

const vendor = path.join(__dirname, '..', 'Terminal', 'vendor');
fs.mkdirSync(vendor, { recursive: true });
for (const [pkg, assets] of Object.entries({
  '@xterm/xterm': ['lib/xterm.js', 'css/xterm.css', 'LICENSE'],
  '@xterm/addon-fit': ['lib/addon-fit.js', 'LICENSE'],
  '@xterm/addon-search': ['lib/addon-search.js', 'LICENSE'],
})) {
  for (const asset of assets) {
    const fileName = asset === 'LICENSE' ? pkg.split('/')[1] + '.LICENSE' : path.basename(asset);
    fs.copyFileSync(path.join(__dirname, '..', 'node_modules', pkg, asset), path.join(vendor, fileName));
  }
}

