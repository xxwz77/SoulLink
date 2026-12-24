using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class FlowEditorWindow
{
    private void AddModuleSelector(FlowNode node,string label)
    {
        var list = new ComboBox { MinHeight=32, Margin=new Thickness(0,5,0,0) };
        AutomationProperties.SetName(list,label);
        const string key=FlowNodeCatalog.ModuleChoiceKey;
        void Load()
        {
            var current=node.Get(key);
            list.Items.Clear();
            foreach(var item in FlowModuleActions.Options(node))
            {
                var row=new ComboBoxItem { Content=item.Title, Tag=item.Id };
                list.Items.Add(row);
                if (current==item.Id) list.SelectedItem=row;
            }
            if(list.SelectedIndex<0)
            {
                string hint=current.Length!=0 ? "原项目不可用，请重新选择" :
                    list.Items.Count==0 ? "暂无可选项目" : "请选择" + label;
                list.Items.Insert(0,new ComboBoxItem {Content=hint,IsEnabled=false});
                list.SelectedIndex=0;
            }
        }
        Load();
        list.SelectionChanged+=(_,_)=>{
            if(list.SelectedItem is not ComboBoxItem {Tag:string id} || node.Get(key)==id) return;
            node.Set(key,id);
            MarkDirty();
            Canvas.Redraw();
        };
        PropPanel.Children.Add(new TextBlock {Text=label, Margin=new Thickness(0,10,0,0),
            Foreground=UiBrush.Get("TextPrimary"), FontWeight=FontWeights.SemiBold});
        PropPanel.Children.Add(list);
        _propUi.Add(list);
    }
}
