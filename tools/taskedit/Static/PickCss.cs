namespace SoulLink.TaskEdit
{
    internal static partial class TaskEditStatic
    {
        private const string PickCss = """
.main:has(.pick-layout) { max-width:none; }
.pick-layout {
  display:grid;
  grid-template-columns:minmax(15rem,22rem) minmax(0,1fr);
  grid-template-areas:"basics templates" "original templates" "advanced templates" ". templates";
  grid-template-rows:auto auto auto minmax(0,1fr);
  align-items:start;
  gap:10px 16px;
}
.pick-layout > .card { min-width:0; margin:0; }
.pick-basics { grid-area:basics; }
.pick-template { grid-area:templates; }
.pick-original { grid-area:original; }
.pick-advanced { grid-area:advanced; }
.pick-setting {
  display:grid;
  grid-template-columns:minmax(0,1fr) minmax(4rem,9rem);
  align-items:center;
  gap:4px 12px;
  padding:8px 0;
  border-bottom:1px solid var(--line);
}
.pick-setting:first-child { padding-top:0; }
.pick-setting:last-child { padding-bottom:0; border-bottom:0; }
.pick-setting > label:first-child { color:var(--fg2); overflow-wrap:anywhere; }
.pick-setting > .sw, .pick-setting > input, .pick-setting > select { justify-self:end; }
.pick-setting > .desc { grid-column:1/-1; margin:0; }
.pick-layout h3 { font-size:14px; margin:10px 0 6px; }
.pick-layout h4 { font-size:13px; margin:8px 0 5px; color:var(--fg2); }
.pick-title { display:flex; align-items:baseline; justify-content:space-between; gap:8px; }
.pick-title h3 { margin:0 0 9px; font-size:16px; }
.pick-layout .desc, .pick-title .meta, .pick-source, .pick-item small {
  font-size:12px;
  color:var(--fg3);
}
.pick-scope, .pick-modes, .pick-add-row {
  display:grid;
  grid-template-columns:repeat(2,minmax(0,1fr));
  gap:5px;
}
.pick-scope, .pick-modes {
  width:min(100%,30rem);
  padding:3px;
  border:1px solid var(--line);
  border-radius:10px;
  background:var(--panel2);
}
.pick-scope .btn, .pick-modes .btn, .pick-scope select {
  min-width:0;
  min-height:34px;
  border-color:transparent;
}
.pick-scope [aria-pressed="true"], .pick-scope select[data-active="true"],
.pick-modes [data-template-mode][aria-pressed="true"] {
  background:var(--tag);
  border-color:var(--acc);
  color:var(--fg);
  font-weight:600;
}
.pick-modes { margin-top:7px; }
.pick-list-label { font-size:13px; font-weight:600; color:var(--fg2); margin:9px 0 0; }
.pick-filter-bar {
  display:grid;
  grid-template-columns:minmax(9rem,2fr) repeat(3,minmax(0,1fr));
  gap:6px;
  margin:10px 0 5px;
}
.pick-filter-bar > * { min-width:0; max-width:none; min-height:32px; }
.pick-filter-bar input[type="search"] { max-width:none; }
.pick-template-list {
  display:grid;
  grid-template-columns:repeat(auto-fill,minmax(min(100%,13.5rem),1fr));
  gap:6px;
  max-height:max(12rem,calc(100dvh - 21rem));
  overflow:auto;
  scrollbar-width:thin;
  scrollbar-gutter:stable;
  margin-top:8px;
  padding:1px 3px 1px 1px;
  color:var(--fg2);
}
.pick-template-list > .desc { grid-column:1/-1; }
.pick-template-row, .pick-native-row {
  display:flex;
  justify-content:space-between;
  align-items:center;
  gap:10px;
  padding:7px 10px;
  border:1px solid var(--line);
  border-radius:8px;
  background:var(--panel2);
}
.pick-template-row { min-height:43px; cursor:pointer; }
.pick-template-row:hover { background:var(--hover); }
.pick-template-row:focus-within { border-color:var(--acc); }
.pick-template-row input { flex:none; inline-size:17px; block-size:17px; margin:0; accent-color:var(--acc); }
.pick-item { display:grid; gap:1px; min-width:0; line-height:1.35; color:var(--fg); overflow-wrap:anywhere; }
.pick-native-row > span, .pick-source { overflow-wrap:anywhere; }
.pick-add-row { grid-template-columns:minmax(0,1fr) auto; }
.pick-native-list { display:grid; gap:5px; margin:6px 0 10px; }
.pick-native-list:empty { margin:0; }
.pick-source { margin-top:10px; }
@media (max-width:850px) {
  .pick-layout { grid-template-columns:minmax(0,1fr); grid-template-areas:"basics" "templates" "original" "advanced"; grid-template-rows:auto; }
  .pick-filter-bar { grid-template-columns:repeat(3,minmax(0,1fr)); }
  .pick-filter-bar input[type="search"] { grid-column:1/-1; }
  .pick-template-list { max-height:clamp(11rem,42dvh,28rem); }
  .pick-layout summary, .pick-layout .btn, .pick-layout select, .pick-layout input:not([type="checkbox"]) { min-height:42px; }
  .pick-layout select, .pick-layout input:not([type="checkbox"]) { font-size:16px; }
  .pick-setting .sw { width:42px; height:24px; }
  .pick-setting .sw i::before { width:18px; height:18px; }
  .pick-setting .sw input:checked + i::before { transform:translateX(18px); }
  .pick-filter-bar select { padding-inline:4px; }
  .pick-template-row { min-height:49px; }
  .pick-template-row input { inline-size:19px; block-size:19px; }
}
""";
    }
}
