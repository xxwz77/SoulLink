namespace SoulLink.TaskEdit
{
    internal static partial class TaskEditStatic
    {
        private const string EditorCss = """
:root {
  --editor-primary: var(--acc);
  --editor-primary-fg: var(--bg);
  --editor-shadow: 0 2px 4px color-mix(in srgb, var(--fg) 5%, transparent);
  --editor-float: 0 12px 32px color-mix(in srgb, var(--bg) 85%, #000);
}
:root[data-theme="light"] {
  --editor-primary: var(--acc);
  --editor-primary-fg: var(--panel);
  --editor-float: 0 10px 32px color-mix(in srgb, var(--fg) 20%, transparent);
}
[hidden] { display: none !important; }
button { font-family: inherit; }
button:focus-visible, summary:focus-visible {
  outline: 2px solid var(--acc);
  outline-offset: 2px;
}
.top {
  position: relative;
  z-index: 1;
  display: grid;
  grid-template-columns: minmax(130px, 1fr) auto minmax(130px, 1fr);
  gap: 12px;
  padding: max(9px, env(safe-area-inset-top)) max(18px, env(safe-area-inset-right)) 9px max(18px, env(safe-area-inset-left));
  min-height: 60px;
}
.editor-brand, .top-tools { display: flex; min-width: 0; align-items: center; gap: 8px; }
.editor-brand .brand { font-size: 15px; font-weight: 650; letter-spacing: .2px; }
.brand-mark {
  display: grid;
  place-items: center;
  flex: 0 0 30px;
  height: 30px;
  border-radius: 9px;
  background: linear-gradient(135deg, var(--acc2), var(--acc));
  color: #fff;
  font-weight: 700;
  font-size: 15px;
}
.top-tools { justify-content: flex-end; }
.top-tools .account-choice, .top-tools select { max-width: min(180px, 100%); }
.account-choice {
  overflow: hidden;
  text-overflow: ellipsis;
  text-align: left;
  min-width: 64px;
}
.account-choice:not(:disabled)::after { content: " ▾"; color: var(--fg3); }
.top .tabs { display: flex; overflow: visible; border: 1px solid var(--line); padding: 3px; gap: 3px; }
.top .tab { min-height: 34px; white-space: nowrap; font-weight: 600; }
.top .tab.on { background: var(--tag); color: var(--acc); }
.top .tab:disabled { cursor: default; }
.icon-btn, .task-menu { min-width: 36px; min-height: 36px; padding: 0 7px; }
.icon-btn { font-size: 21px; line-height: 1; }
#themeBtn { min-width: 32px; min-height: 32px; font-size: 15px; }
.canvas { width: 100%; }
html[data-embedded] {
  --inset: clamp(14px, 3vw, 36px);
  --surface: linear-gradient(150deg, #ffffff0f, transparent 47%), var(--glass-card, var(--panel));
  --rim: var(--glass-rim, var(--line));
}
html[data-embedded] body { background: transparent; }
html[data-embedded] :is(.canvas,.dragon-order,.dragon-config,.group-library,.group-inspector,.pick-template-list) {
  scrollbar-color: var(--line2) transparent;
  scrollbar-width: thin;
}
html[data-embedded][data-motion="off"] *,
html[data-embedded][data-motion="off"] *::before,
html[data-embedded][data-motion="off"] *::after { transition: none; animation: none; }
html[data-embedded] :is(.editor-brand, .editor-overview, #themeBtn, #accountLabel) { display: none; }
html[data-embedded] .top {
  display: flex;
  flex-wrap: nowrap;
  gap: 8px;
  min-height: 0;
  margin-inline: var(--inset);
  padding: 5px 8px;
  border: 1px solid var(--rim);
  border-radius: 17px;
  background: var(--surface);
  box-shadow: var(--glass-shadow);
}
html[data-embedded] .top-tools { margin-inline-start: auto; }
html[data-embedded] .top .tabs { gap: 4px; padding: 0; border: 0; background: transparent; }
html[data-embedded] .top .tab { padding-inline: clamp(5px, 1.4vw, 13px); border-radius: 11px; }
html[data-embedded] .top .tab.on { box-shadow: inset 0 1px 1px #fff4, 0 1px 4px #10172d18; }
html[data-embedded] .canvas { padding-inline: var(--inset); }
html[data-embedded] :is(.dragon-toolbar,.dragon-order,.dragon-config,.group-library,.group-inspector,.group-workspace,.pick-layout > .card) {
  background: var(--surface);
  border: 1px solid var(--rim);
  border-radius: 20px;
  box-shadow: var(--glass-shadow);
  padding: clamp(10px, 1.2vw, 16px);
}
html[data-embedded] .dragon-toolbar { padding-block: 9px; border-radius: 17px; }
html[data-embedded] :is(.task-row,.group-task,.card) { border-radius: 14px; }
html[data-embedded] .pick-layout > .card { padding: 0; }
html[data-embedded] :is(.task-row:not([aria-selected="true"],.marked),.group-task) { background: var(--glass-chrome,var(--panel)); }
html[data-embedded] :is(.btn,select,input[type=text],input[type=search],input[type=number]) { border-radius: 11px; }
html[data-embedded] .editor-footer {
  margin-inline: var(--inset);
  margin-bottom: max(10px, env(safe-area-inset-bottom));
  padding: 8px 12px;
  border: 1px solid var(--rim);
  border-radius: 17px;
  box-shadow: var(--glass-shadow);
  background: var(--glass-chrome,var(--panel));
}
html[data-embedded] :is(.menu,.modal) { background: var(--glass-control,var(--panel)); border-color: var(--rim); }
@media (max-width: 840px) {
  html[data-embedded] .group-workspace { padding: 8px; }
}
@media (max-width: 500px) {
  html[data-embedded] .dragon-profile h2 { position: absolute; width: 1px; height: 1px; clip-path: inset(50%); overflow: hidden; }
  html[data-embedded] .dragon-profile select { flex-basis: 3rem; }
  html[data-embedded] .dragon-profile .btn { padding-inline: 6px; }
  html[data-embedded] .dragon-runtime { flex: 1; justify-content: space-between; }
  html[data-embedded] .group-task-icon { display: none; }
}
@media (max-height: 540px) {
  html[data-embedded] .dragon-editor .dragon-layout { flex: 1 0 170px; }
  html[data-embedded] .dragon-order, html[data-embedded] .dragon-config { overscroll-behavior: auto; }
  html[data-embedded] .editor-footer { margin-bottom: 3px; padding-block: 3px; }
}
.editor-footer {
  display: flex;
  align-items: center;
  gap: 12px;
  flex: 0 0 auto;
  padding: 9px max(18px, env(safe-area-inset-right)) max(9px, env(safe-area-inset-bottom)) max(18px, env(safe-area-inset-left));
  border-top: 1px solid var(--line);
  background: var(--panel);
}
.editor-footer .ver { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.editor-footer-actions { display: flex; gap: 8px; margin-left: auto; }
.editor-footer .btn { min-height: 38px; min-width: 100px; font-weight: 600; }
.editor-footer #dRun { min-width: 130px; }
.editor-footer .btn.pri { background: var(--editor-primary); border-color: var(--editor-primary); color: var(--editor-primary-fg); }
.editor-footer .btn.pri:hover:not(:disabled) { filter: brightness(.93); }
.toast { bottom: calc(64px + env(safe-area-inset-bottom)); max-width: calc(100vw - 24px); }

.task-row {
  display: flex;
  align-items: center;
  min-width: 0;
  gap: 10px;
  padding: 7px 10px;
  border: 1px solid var(--line);
  border-radius: 9px;
  background: var(--panel);
  box-shadow: var(--editor-shadow);
}
.task-row + .task-row { margin-top: 7px; }
.task-row[aria-selected="true"] { border-color: var(--acc); background: var(--tag); }
.task-grip {
  display: inline-grid;
  place-items: center;
  border: 0;
  padding: 0;
  background: transparent;
  color: var(--fg3);
  min-width: 28px;
  min-height: 36px;
  cursor: grab;
  user-select: none;
  touch-action: none;
}
.task-grip:active { cursor: grabbing; }
.task-grip:empty::before { content: "⠿"; font-size: 16px; }
.task-copy { flex: 1; min-width: 0; overflow-wrap: anywhere; }
.task-menu { font-size: 20px; line-height: 1; }
.task-row.dragging { opacity: .45; }
.task-row.drop-before { box-shadow: 0 -2px var(--acc); }
.task-row.drop-after { box-shadow: 0 2px var(--acc); }
.task-drag-ghost {
  position: fixed;
  z-index: 8900;
  pointer-events: none;
  opacity: .93;
  box-shadow: var(--editor-float);
}
.sw:focus-within { outline: 2px solid var(--acc); outline-offset: 2px; border-radius: 999px; }
input[type=checkbox], input[type=radio] { accent-color: var(--acc); }
.menu { max-width: calc(100vw - 16px); max-height: calc(100dvh - 16px); overflow: auto; box-shadow: var(--editor-float); }
.menu .item {
  width: 100%;
  min-height: 34px;
  border: 0;
  background: transparent;
  text-align: left;
  white-space: normal;
  display: block;
}
.menu .item[aria-current="true"] { background: var(--tag); color: var(--fg); }
.menu .item:disabled { cursor: default; opacity: .58; }
.menu .item.danger { color: var(--err); }
.menu .item small { display: block; color: var(--fg3); margin-top: 2px; }
.menu-backdrop { position: fixed; z-index: 8999; inset: 0; background: #0008; }
.menu.sheet {
  inset: auto 0 0;
  width: min(100%, 520px);
  margin-inline: auto;
  max-width: 100%;
  max-height: min(82dvh, 720px);
  padding: 0 10px max(10px, env(safe-area-inset-bottom));
  border-radius: 16px 16px 0 0;
  overscroll-behavior: contain;
}
.menu-heading {
  position: sticky;
  top: 0;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  padding: 9px 9px 8px 11px;
  border-bottom: 1px solid var(--line);
  background: var(--panel2);
}
.menu.sheet .item { min-height: 44px; padding-block: 9px; font-size: 15px; }

@media (max-width: 760px) {
  .top {
    grid-template-columns: auto minmax(0, 1fr);
    gap: 6px 8px;
    padding: max(6px, env(safe-area-inset-top)) max(10px, env(safe-area-inset-right)) 5px max(10px, env(safe-area-inset-left));
  }
  .top .tabs { grid-column: 1 / -1; grid-row: 2; }
  .top .tab { flex: 1; min-height: 38px; padding-inline: 6px; }
  .top-tools { grid-column: 2; grid-row: 1; gap: 5px; }
  .top-tools .account-choice { min-width: 0; }
  .canvas { padding: 10px max(10px, env(safe-area-inset-right)) 12px max(10px, env(safe-area-inset-left)); }
  .editor-footer {
    padding: 8px max(10px, env(safe-area-inset-right)) max(8px, env(safe-area-inset-bottom)) max(10px, env(safe-area-inset-left));
  }
  .editor-footer .ver { display: none; }
  .editor-footer-actions { flex: 1; }
  .editor-footer .btn { flex: 1; min-height: 44px; min-width: 0; }
  .editor-footer #dRun { flex: 1.55; }
  .task-grip, .task-menu { min-height: 44px; }
  .task-grip { min-width: 32px; }
  .task-menu { min-width: 40px; }
  .mask { padding: 12px; }
  .modal > .mb { min-height: 0; overscroll-behavior: contain; }
  input[type=text], input[type=number], input[type=search], select, textarea { font-size: 16px; }
}
""";
    }
}
