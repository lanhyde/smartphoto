// SmartPhoto 地图页的脚本（式样书 docs/design/map.md 3.2）。
// 和应用的约定：
//   页面 → 应用（chrome.webview.postMessage）：
//     {type:'ready'}                        页面准备好了，可以发照片了
//     {type:'open', ids:[...]}              点了一个圆点：这些照片
//     {type:'view', center:[lng,lat], zoom} 停下来时的位置（应用记住，下次打开回到这里）
//     {type:'fallback', reason}             在线地图用不了，退回了简易地图
//     {type:'restored'}                     网络恢复了，换回了在线地图
//     {type:'perf', fps, ms}                一次拖动 / 缩放的帧率（诊断用）
//     {type:'pick', center:[lng,lat], zoom, user}  选点模式：地图停下时十字所在的位置（user = 是用户拖的，不是应用设的）
//   应用 → 页面（ExecuteScriptAsync 调 window.smartphoto.setPhotos(data)）：
//     data = { points: [[lng, lat, key], ...], thumbs: { id: "ab/123_..._320.jpg" }, view: {center, zoom} | null }
//     key = 拍摄时间（从 1900 年起的秒数）× 1e6 + 照片 id：聚合时取最大的 key，就得到最新那张的 id。
//   选点模式（map.html?pick=1，「调整位置」面板里用，docs/design/date-location.md 3.4）：
//     中间有个十字，拖地图或点一下把位置移到十字下；应用用 window.smartphoto.setCenter(lng, lat, zoom) 移过去。
import * as maplibregl from './lib/maplibre-gl.js';

maplibregl.setWorkerUrl(new URL('./lib/maplibre-gl-worker.js', location.href).href);

const ONLINE_STYLE = 'https://tiles.openfreemap.org/styles/liberty';
const KEY_ID = 1e6;
const params = new URLSearchParams(location.search);
const online = params.get('online') === '1';
const pickMode = params.get('pick') === '1';
const post = msg => window.chrome?.webview?.postMessage(msg);

// 简易地图：应用自带的底图（不联网也能看）。
// 配色照在线地图（OpenStreetMap 风格的浅色）：两种地图切换时看起来像同一张图。
// 数据见 tools/geodata/build_basemap.py：Natural Earth 1:1000 万（陆地、湖、国界、省界）+ GeoNames 城市（中日文名、按人口分级）。
// 地名：中日文用系统字体画（localIdeographFontFamily），数字和拉丁字母用自带的 Noto Sans（只有 0-255 这一段）。
const offlineStyle = {
  version: 8,
  glyphs: location.origin + '/glyphs/{fontstack}/{range}.pbf',
  sources: {
    land: { type: 'geojson', data: 'basemap/land.json', attribution: 'Natural Earth · GeoNames' },
    lakes: { type: 'geojson', data: 'basemap/lakes.json' },
    borders: { type: 'geojson', data: 'basemap/borders.json' },
    provinces: { type: 'geojson', data: 'basemap/provinces.json' },
    places: { type: 'geojson', data: 'basemap/places.json' },
  },
  layers: [
    { id: 'sea', type: 'background', paint: { 'background-color': '#aad3df' } },
    { id: 'land', type: 'fill', source: 'land', paint: { 'fill-color': '#f2efe9' } },
    { id: 'lakes', type: 'fill', source: 'lakes', paint: { 'fill-color': '#aad3df' } },
    { id: 'coast', type: 'line', source: 'land', paint: { 'line-color': '#8cbccc', 'line-width': ['interpolate', ['linear'], ['zoom'], 2, 0.5, 8, 1.2] } },
    { id: 'provinces', type: 'line', source: 'provinces', minzoom: 3,
      paint: { 'line-color': '#b39fcb', 'line-width': ['interpolate', ['linear'], ['zoom'], 3, 0.6, 8, 1.4], 'line-dasharray': [3, 2] } },
    { id: 'borders', type: 'line', source: 'borders',
      paint: { 'line-color': '#9e7fb8', 'line-width': ['interpolate', ['linear'], ['zoom'], 1, 0.8, 8, 2.2] } },
    { id: 'places', type: 'symbol', source: 'places',
      // z = 从第几级缩放开始显示（人口越多越早）；同一处挤不下时人口多的优先
      filter: ['<=', ['get', 'z'], ['zoom']],
      layout: {
        'text-field': ['get', 'n'],
        'text-font': ['Noto Sans Regular'],
        'text-size': ['interpolate', ['linear'], ['get', 'p'], 50000, 11, 1000000, 13, 10000000, 15],
        'symbol-sort-key': ['-', ['get', 'p']],
        'text-padding': 4,
      },
      paint: { 'text-color': '#3a3a3a', 'text-halo-color': 'rgba(255,255,255,0.9)', 'text-halo-width': 1.4 } },
  ],
};

let usingOnline = online;
let photos = { type: 'FeatureCollection', features: [] };
let thumbs = {};

const map = new maplibregl.Map({
  container: 'map',
  style: online ? ONLINE_STYLE : offlineStyle,
  center: [139.8, 35.7],
  zoom: 2,
  attributionControl: { compact: true },
  // 中日韩文字用系统字体画，不用下载字形文件
  localIdeographFontFamily: '"Microsoft YaHei UI", "Yu Gothic UI", "Meiryo", sans-serif',
  dragRotate: false,
  pitchWithRotate: false,
});
map.touchZoomRotate.disableRotation();
map.addControl(new maplibregl.NavigationControl({ showCompass: false }), 'top-right');

// ---------------- 在线地图用不了就退回简易地图 ----------------

let tileErrors = 0;
let styleReady = false;   // 在线样式本身拿到了没有（map.isStyleLoaded() 在图块加载中也是 false，不能用它判断）
let fellBack = false;     // 是「在线地图用不了」退回的简易地图（不是用户选的简易地图）
let retryTimer = 0;

function fallBack(reason) {
  if (!usingOnline) return;
  usingOnline = false;
  fellBack = true;
  map.setStyle(offlineStyle);
  post({ type: 'fallback', reason });
  // 退回以后每 60 秒试一次能不能回到在线地图
  clearInterval(retryTimer);
  retryTimer = setInterval(tryRestoreOnline, 60000);
}

/** 退回过简易地图时：先只取一下在线样式（几 KB），拿得到就换回在线地图。位置、缩放、照片圆点都不变。 */
async function tryRestoreOnline() {
  if (!fellBack || usingOnline) return;
  try {
    const r = await fetch(ONLINE_STYLE, { cache: 'no-store' });
    if (!r.ok) return;
  } catch {
    return;   // 还是连不上
  }
  if (!fellBack) return;
  fellBack = false;
  clearInterval(retryTimer);
  usingOnline = true;
  styleReady = false;
  tileErrors = 0;
  map.setStyle(ONLINE_STYLE);
  setTimeout(() => { if (usingOnline && !styleReady) fallBack('timeout'); }, 15000);
  post({ type: 'restored' });
}
// 系统说网络连上了：马上试一次
window.addEventListener('online', tryRestoreOnline);

map.on('error', e => {
  if (!usingOnline) return;
  // 样式本身拿不到，或者连着 4 个图块都失败：认为没联网 / 服务器连不上。偶尔失败一个图块不退回
  if (!styleReady || ++tileErrors >= 4) fallBack(String(e.error?.message ?? e.error ?? 'error'));
});
// 图块加载成功一个就清零（只算「连着失败」）
map.on('data', e => { if (e.dataType === 'source' && e.tile) tileErrors = 0; });
// 15 秒还拿不到样式也退回
setTimeout(() => { if (usingOnline && !styleReady) fallBack('timeout'); }, 15000);

// 换了样式（第一次、或者退回简易地图）以后，照片数据源要重新加上
map.on('style.load', () => {
  if (usingOnline) styleReady = true;
  if (map.getSource('photos')) return;
  map.addSource('photos', {
    type: 'geojson', data: photos, cluster: true, clusterRadius: 56, clusterMaxZoom: 18,
    clusterProperties: { newest: ['max', ['get', 'k']] },
  });
  // 不画出来，只用来算聚合；圆点是下面的 HTML 元素
  map.addLayer({ id: 'photos-hit', type: 'circle', source: 'photos', paint: { 'circle-radius': 0, 'circle-opacity': 0 } });
});

// ---------------- 照片圆点（HTML 元素） ----------------

const markers = new Map();   // key → { marker, el }
let markersOnScreen = new Map();

function makeMarker(newestKey, count, lngLat, clusterId) {
  const id = Math.round(newestKey % KEY_ID);
  const el = document.createElement('div');
  el.className = 'photo-marker';
  const img = document.createElement('img');
  const rel = thumbs[id];
  if (rel) img.src = 'https://thumbs.smartphoto/' + rel.split('/').map(encodeURIComponent).join('/');
  img.alt = '';
  el.appendChild(img);
  if (count > 1) {
    const c = document.createElement('span');
    c.className = 'count';
    c.textContent = count >= 1000 ? (count / 1000).toFixed(1) + 'k' : String(count);
    el.appendChild(c);
  }
  el.title = count > 1 ? `${count} 张` : '1 张';
  el.addEventListener('click', ev => {
    ev.stopPropagation();
    openGroup(clusterId, id);
  });
  return new maplibregl.Marker({ element: el, anchor: 'center' }).setLngLat(lngLat);
}

async function openGroup(clusterId, singleId) {
  if (clusterId == null) { post({ type: 'open', ids: [singleId] }); return; }
  const leaves = await map.getSource('photos').getClusterLeaves(clusterId, Infinity, 0);
  post({ type: 'open', ids: leaves.map(f => Math.round(f.properties.k % KEY_ID)) });
}

function updateMarkers() {
  if (!map.getSource('photos') || !map.isSourceLoaded('photos')) return;
  const next = new Map();
  for (const f of map.querySourceFeatures('photos')) {
    const p = f.properties;
    const isCluster = !!p.cluster;
    const key = isCluster ? 'c' + p.cluster_id : 'p' + p.k;
    if (next.has(key)) continue;
    let m = markers.get(key);
    if (!m) {
      m = makeMarker(isCluster ? p.newest : p.k, isCluster ? p.point_count : 1, f.geometry.coordinates, isCluster ? p.cluster_id : null);
      markers.set(key, m);
    }
    next.set(key, m);
    if (!markersOnScreen.has(key)) m.addTo(map);
  }
  for (const [key, m] of markersOnScreen) if (!next.has(key)) m.remove();
  markersOnScreen = next;
}
map.on('render', updateMarkers);

// ---------------- 从大图跳过来的那张（标出来） ----------------

// 圆点显示的是一组里最新的那张，跳过来的那张可能被聚合在别的照片下面：在它的位置上方单独插一个带蓝框的大缩略图，
// 点它打开这张；点地图别处、重新发照片时拿掉。
let focusMarker = null;

function clearFocus() {
  if (focusMarker) { focusMarker.remove(); focusMarker = null; }
}

function showFocus(lng, lat, id) {
  clearFocus();
  const el = document.createElement('div');
  el.className = 'focus-marker';
  const img = document.createElement('img');
  const rel = thumbs[id];
  if (rel) img.src = 'https://thumbs.smartphoto/' + rel.split('/').map(encodeURIComponent).join('/');
  img.alt = '';
  el.appendChild(img);
  el.title = '刚才看的这张';
  el.addEventListener('click', ev => {
    ev.stopPropagation();
    post({ type: 'open', ids: [id] });
  });
  focusMarker = new maplibregl.Marker({ element: el, anchor: 'bottom', offset: [0, -26] }).setLngLat([lng, lat]).addTo(map);
}

map.on('click', clearFocus);

// ---------------- 记位置、量帧率 ----------------

let moveStart = 0, frames = 0;
let appMove = false;   // 选点模式：这次移动是应用调 setCenter 引起的
map.on('movestart', () => { moveStart = performance.now(); frames = 0; });
map.on('render', () => { if (moveStart) frames++; });
map.on('moveend', () => {
  const ms = performance.now() - moveStart;
  if (moveStart && ms > 400) post({ type: 'perf', fps: Math.round(frames / (ms / 1000)), ms: Math.round(ms) });
  moveStart = 0;
  const c = map.getCenter();
  if (pickMode) post({ type: 'pick', center: [c.lng, c.lat], zoom: map.getZoom(), user: !appMove });
  else post({ type: 'view', center: [c.lng, c.lat], zoom: map.getZoom() });
  appMove = false;
});

if (pickMode) {
  document.getElementById('crosshair').hidden = false;
  // 点一下：把那个点移到十字下
  map.on('click', e => map.easeTo({ center: e.lngLat, duration: 300 }));
}

// ---------------- 应用调用的接口 ----------------

window.smartphoto = {
  setPhotos(data) {
    thumbs = data.thumbs ?? {};
    photos = {
      type: 'FeatureCollection',
      features: (data.points ?? []).map(([lng, lat, k]) => ({ type: 'Feature', geometry: { type: 'Point', coordinates: [lng, lat] }, properties: { k } })),
    };
    for (const m of markersOnScreen.values()) m.remove();
    clearFocus();
    markers.clear();
    markersOnScreen = new Map();
    const src = map.getSource('photos');
    if (src) src.setData(photos);
    if (data.view) map.jumpTo({ center: data.view.center, zoom: data.view.zoom });
    else this.showAll(false);
  },
  /** 应用切回地图页时调：如果是退回的简易地图，马上试一次在线地图。 */
  retryOnline() { tryRestoreOnline(); },
  /** 飞到一张照片的位置（大图里点了地名），至少放大到 16 级；给了 id 时把这张标出来。 */
  focus(lng, lat, id) {
    map.flyTo({ center: [lng, lat], zoom: Math.max(map.getZoom(), 16), duration: 900 });
    if (id != null) showFocus(lng, lat, id);
  },
  /** 选点模式：移到这个位置（搜到的地名、粘贴的坐标、最近用过的）。 */
  setCenter(lng, lat, zoom) {
    appMove = true;
    map.jumpTo({ center: [lng, lat], zoom: zoom ?? map.getZoom() });
    // jumpTo 同步触发 moveend；位置没变时不触发，这里复位
    appMove = false;
  },
  /** 缩放到能看见所有照片。 */
  showAll(animate = true) {
    if (photos.features.length === 0) return;
    const b = new maplibregl.LngLatBounds();
    for (const f of photos.features) b.extend(f.geometry.coordinates);
    map.fitBounds(b, { padding: 80, maxZoom: 15, duration: animate ? 800 : 0 });
  },
};

map.once('load', () => post({ type: 'ready', online: usingOnline }));
