namespace SoulLink.TaskEdit
{
    internal static partial class TaskEditStatic
    {
        private const string DragonCss = """
.dragon-editor{display:flex;flex-direction:column;height:100%;min-height:0}
.dragon-toolbar{display:flex;align-items:center;justify-content:space-between;flex-wrap:wrap;gap:10px;margin-bottom:12px}
.dragon-profile{display:flex;flex:1 1 auto;align-items:center;flex-wrap:wrap;gap:8px;min-width:0}
.dragon-profile h2{font-size:18px;margin:0;white-space:nowrap}
.dragon-profile select{flex:0 1 16rem;width:100%;min-width:0}
#dCreate{border-color:var(--acc);background:var(--tag);color:var(--fg);font-weight:600}
#dCreate:hover{background:var(--hover)}
.dragon-toolbar .dragon-runtime{margin:0;max-width:100%}
.dragon-runtime #dState{overflow-wrap:anywhere}
.dragon-view-switch{display:none}
.dragon-editor .dragon-layout{flex:1;min-height:0;grid-template-columns:minmax(16rem,2fr) minmax(0,3fr);align-items:stretch}
.dragon-order,.dragon-config{min-height:0;overflow:auto;overscroll-behavior:contain;padding:11px;
  border:1px solid var(--line);border-radius:12px;background:color-mix(in srgb,var(--panel) 75%,transparent)}
.dragon-layout .native-tools h3{margin:0 auto 0 0;font-size:15px}
.dragon-controls{margin:0;padding:0;border:0;min-width:0}
.dragon-controls[disabled] .task-grip{pointer-events:none;cursor:default}
.dragon-task-row.marked{outline:1px solid var(--warn);background:color-mix(in srgb,var(--warnbg) 50%,var(--panel))}
.dragon-start-mark{display:block;color:var(--warn);font-size:12px}
.dragon-config .body>.field{display:grid;grid-template-columns:minmax(6rem,1fr) minmax(0,1.4fr);align-items:center}
.dragon-config .body>.field>label{padding:0;line-height:1.4}
.dragon-config .body>.field>.ctl .sw{vertical-align:middle}
@media(max-width:800px){
  .dragon-toolbar{gap:7px;margin-bottom:9px}
  .dragon-profile h2{flex-basis:100%}
  .dragon-profile select{flex:1 1 7rem}
  .dragon-profile .btn{min-height:38px;padding-inline:8px}
  .dragon-toolbar .dragon-runtime{padding:4px 8px}
  .dragon-view-switch{display:flex;gap:4px;padding:4px;margin:0 0 9px;border:1px solid var(--line);border-radius:10px;background:var(--panel2)}
  .dragon-view-switch .btn{flex:1;min-height:42px;border-color:transparent}
  .dragon-view-switch .btn[aria-pressed=true]{background:var(--editor-primary);border-color:var(--editor-primary);color:var(--editor-primary-fg)}
  .dragon-editor .dragon-layout{grid-template-columns:minmax(0,1fr)}
  .dragon-layout[data-view=order] .dragon-config,.dragon-layout[data-view=config] .dragon-order{display:none}
  .dragon-order,.dragon-config{padding:0;border:0;background:none}
  .dragon-config .native-tools{display:none}
  .dragon-config .card>summary{padding-block:11px}
  .dragon-config .body>.field{gap:8px}
}
""";
    }
}
