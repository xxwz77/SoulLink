namespace SoulLink.TaskEdit
{
    internal static partial class TaskEditStatic
    {
        private const string GroupCss = """
.group-editor{
  display:grid;grid-template-columns:clamp(10rem,16vw,14rem) minmax(0,1fr) clamp(15rem,29vw,23rem);
  align-items:start;gap:14px;min-width:0
}
.group-editor-settings{grid-template-columns:clamp(10rem,16vw,14rem) minmax(0,1fr)}
.group-library,.group-inspector{
  min-width:0;padding:14px;border:1px solid var(--line);border-radius:14px;
  background:var(--panel);position:sticky;top:0;max-height:calc(100dvh - 140px);overflow:auto
}
.group-library{display:flex;flex-direction:column;gap:4px}
.group-library h2,.group-inspector h2,.group-name{font-size:16px;margin:0}
.group-library h2{flex:none;padding:0 8px 7px}
.group-choice{
  flex:none;min-height:36px;
  text-align:left;font:inherit;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;
  border:1px solid transparent;border-radius:8px;background:transparent;color:var(--fg);
  cursor:pointer;padding:7px 9px
}
.group-choice:hover{background:var(--hover);color:var(--fg)}
.group-choice.selected{
  color:var(--fg);border-color:var(--acc);
  background:color-mix(in srgb,var(--acc) 10%,var(--panel2))
}
.group-workspace{min-width:0}
.group-header,.group-tools{
  display:flex;align-items:center;justify-content:space-between;gap:8px;margin-bottom:12px
}
.group-name{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.group-header .group-mobile-choice{display:none}
.group-tools{
  padding:7px 9px;border-radius:10px;border:1px solid var(--line);
  background:var(--panel2);justify-content:flex-start
}
.group-task-list{display:flex;flex-direction:column;gap:8px;min-width:0}
.group-task{
  display:flex;align-items:center;gap:8px;min-width:0;padding:5px 8px;
  border:1px solid var(--line);border-radius:11px;
  background:linear-gradient(160deg,var(--panel),var(--panel2));
  box-shadow:0 2px 5px color-mix(in srgb,#000 14%, transparent)
}
.group-task:hover{border-color:var(--line2)}
.group-task.selected{border-color:color-mix(in srgb,var(--acc) 48%,var(--line2))}
.group-task.dragging{opacity:.45}
.group-task.drop-before{box-shadow:0 -3px var(--acc)}
.group-task.drop-after{box-shadow:0 3px var(--acc)}
.group-task-select{
  flex:1;min-width:0;align-self:stretch;display:flex;align-items:center;gap:10px;
  padding:3px 0;border:0;background:none;color:var(--fg);font:inherit;text-align:left;cursor:pointer
}
.group-task-icon{
  display:grid;place-items:center;width:32px;height:32px;flex:none;border-radius:8px;
  background:var(--tag);color:var(--tagfg)
}
.group-task-icon svg{
  width:18px;height:18px;fill:none;stroke:currentColor;stroke-width:1.65;
  stroke-linecap:round;stroke-linejoin:round
}
.group-task-caption{display:flex;flex-direction:column;gap:1px;min-width:0;line-height:1.35}
.group-task-caption strong{overflow-wrap:anywhere;font-weight:600}
.group-task-caption span{color:var(--fg3);font-size:12px}
.group-task .group-task-more{padding:2px 7px;font-size:21px;line-height:1;min-width:33px;min-height:33px}
.group-task-switch{height:40px}
.group-task-switch i{inset:10px 0}
.group-task-switch input:focus-visible+i{outline:2px solid var(--acc);outline-offset:3px}
.group-empty{color:var(--fg3);margin:0;padding:12px}
.group-inspector>header{margin-bottom:12px}
.group-inspector>header span{font-size:12px;color:var(--fg3);overflow-wrap:anywhere}
.group-inspector-back{display:none;margin-bottom:10px}
.group-inspector-modes{display:flex;flex-wrap:wrap;gap:6px;margin-bottom:8px}
.group-inspector-modes [aria-pressed="true"]{
  border-color:var(--acc);background:color-mix(in srgb,var(--acc) 13%,var(--panel2))
}
.group-inspector .field{
  align-items:center;justify-content:space-between;min-height:40px;gap:8px
}
.group-inspector .field > label{flex:0 1 47%;padding:0;min-width:0}
.group-inspector .field .ctl{flex:1;text-align:right;overflow-wrap:anywhere}
.group-inspector .field .ctl input[type=number]{text-align:right}
.group-inspector .field .ctl .sw{vertical-align:middle}
.group-inspector details.card{margin:12px 0 0}
.group-inspector details textarea{width:100%;min-height:120px}
.group-solo-raw{width:100%;margin-bottom:8px}
.group-solo-message{font-size:12px;color:var(--fg3)}
.group-solo-message.error{color:var(--err)}
.group-directory-field{width:100%;max-width:none!important}
.group-picker-search{margin-bottom:8px}
.group-pick-choice small{margin-inline-start:auto;color:var(--fg3);overflow-wrap:anywhere}
.group-pick-choice[hidden]{display:none}
@media(max-width:840px){
  .group-editor,.group-editor-settings{display:block}
  .group-library,.group-name,.group-inspector{display:none}
  .group-editor-inspect .group-workspace{display:none}
  .group-editor-inspect .group-inspector{display:block;position:static;max-height:none}
  .group-editor-inspect .group-inspector-back{display:inline-flex}
  .group-header .group-mobile-choice{
    display:block;flex:1;min-width:0;max-width:none;min-height:42px;
    padding-inline:10px;text-overflow:ellipsis
  }
  .group-header .btn,.group-tools .btn{min-height:42px}
  .group-task{min-height:62px;padding-inline:5px;gap:6px}
  .group-task .group-task-more{min-width:40px;min-height:42px}
  .group-task-icon{width:28px;height:28px}
  .group-task-select{gap:7px}
  .group-inspector .field input,.group-inspector .field select{font-size:16px}
}
""";
    }
}
