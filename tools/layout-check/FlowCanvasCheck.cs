using System;using System.Linq;using System.Reflection;using System.Threading;using System.Windows;using SoulLink.Controls;using SoulLink.Models;
public static class FlowCanvasCheck
{
 static int fails;static void Check(bool ok,string s){Console.WriteLine((ok?"ok   ":"FAIL ")+s);if(!ok)fails++;}
 [STAThread]public static int Main()
 {
  var f=new AutomationFlow();var a=new FlowNode{Id="a",Kind=FlowNodeKind.Condition,Type=FlowNodeType.CondTimeRange,X=0,Y=0};var b=new FlowNode{Id="b",Kind=FlowNodeKind.Condition,Type=FlowNodeType.CondTimeRange,X=350,Y=150};var c=new FlowNode{Id="c",Kind=FlowNodeKind.Action,Type=FlowNodeType.ActDelay,X=700,Y=300};var e=new FlowNode{Id="e",Kind=FlowNodeKind.Terminate,Type=FlowNodeType.ActEndFlow,X=1050,Y=450};f.Nodes.AddRange(new[]{a,b,c,e});
  var canvas=new FlowCanvas{PaintMode=true};canvas.Load(f);canvas.Measure(new Size(2400,1600));canvas.Arrange(new Rect(0,0,2400,1600));
  var t=typeof(FlowCanvas);var begin=t.GetMethod("BeginLink",BindingFlags.Instance|BindingFlags.NonPublic)!;var paint=t.GetMethod("TryPaintLink",BindingFlags.Instance|BindingFlags.NonPublic)!;var finish=t.GetMethod("FinishLink",BindingFlags.Instance|BindingFlags.NonPublic)!;
  begin.Invoke(canvas,new object[]{a,"",null});paint.Invoke(canvas,new object[]{b,new Point(350,150),true});paint.Invoke(canvas,new object[]{c,new Point(700,300),true});
  Check(f.Edges.Count==2&&f.Edges[0].From=="a"&&f.Edges[0].To=="b"&&f.Edges[1].From=="b"&&f.Edges[1].To=="c","画笔同一路径连续连接 A→B→C");
  paint.Invoke(canvas,new object[]{a,new Point(0,0),true});Check(f.Edges.Count==2,"环被拒绝且已有连线保持");
  paint.Invoke(canvas,new object[]{b,new Point(350,150),true});Check(f.Edges.Count==2,"重复连线不增加");
  paint.Invoke(canvas,new object[]{e,new Point(1050,450),true});Check(f.Edges.Count==3&&f.Edges[2].From=="c"&&f.Edges[2].To=="e","可连接 END，并结束本次串联");
  begin.Invoke(canvas,new object[]{e,"",null});Check(f.Edges.Count==3,"END 不能继续连出");
  canvas.PaintMode=false;Check(!canvas.PaintMode,"关闭画笔清理状态");
  var secondRoot=new FlowNode{Id="second-root",Kind=FlowNodeKind.Condition,X=1200,Y=600};
  var left=new FlowNode{Id="left",Kind=FlowNodeKind.Action,X=1550,Y=440};
  var right=new FlowNode{Id="right",Kind=FlowNodeKind.Action,X=1810,Y=460};
  f.Nodes.AddRange(new[]{secondRoot,left,right});
  FlowGraphRules.Connect(f,secondRoot,left,"",out _);
  FlowGraphRules.Connect(f,secondRoot,right,"",out _);
  var edges=f.Edges.Select(edge=>(edge.From,edge.To)).ToArray();
  var bounds=canvas.ArrangeDiagram();
  Check(a.X==b.X&&b.X==c.X&&c.X==e.X&&a.Y<b.Y&&b.Y<c.Y&&c.Y<e.Y,"串联节点按连线自上而下排列");
  Check(left.X>a.X+FlowCanvas.NodeW&&left.X+FlowCanvas.NodeW<right.X&&left.Y==right.Y&&secondRoot.Y<left.Y,
      "同层分支互不重叠，与独立流程分开");
  Check(edges.SequenceEqual(f.Edges.Select(edge=>(edge.From,edge.To)))&&bounds.Contains(new Point(right.X,right.Y)),
      "自动排列只改变节点坐标，保留连线与完整边界");
  var positions=f.Nodes.Select(node=>(node.X,node.Y)).ToArray();
  canvas.ArrangeDiagram();
  Check(positions.SequenceEqual(f.Nodes.Select(node=>(node.X,node.Y))),"重复排列保持相同布局");
  var host = new System.Windows.Controls.Border { Child = canvas };
  bool? handledAtHost = null;
  host.AddHandler(FrameworkElement.RequestBringIntoViewEvent,
      new RequestBringIntoViewEventHandler((_, request) => handledAtHost = request.Handled), true);
  canvas.BringIntoView();
  Check(handledAtHost == true, "聚焦画布发出的整块可见请求不会滚动视口");
  canvas.BringIntoView(new Rect(a.X, a.Y, FlowCanvas.NodeW, FlowCanvas.NodeH));
  Check(handledAtHost == false, "指定节点范围的可见请求仍然有效");

  var visuals = canvas.Children.Cast<UIElement>().ToArray();
  canvas.Select(a);
  var otherNode = canvas.Children.OfType<System.Windows.Controls.Border>().Single(box => ReferenceEquals(box.Tag, b));
  var menu = otherNode.ContextMenu!;
  menu.PlacementTarget = otherNode;
  FlowNode? requested = null;
  canvas.NodeDeleteRequested += node => requested = node;
  var delete = menu.Items.OfType<System.Windows.Controls.MenuItem>().Single(item => Equals(item.Header, "删除节点"));
  Check(requested == null && f.Nodes.Contains(b), "打开节点菜单时保留草稿");
  delete.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
  Check(ReferenceEquals(requested, b), "删除命中右键节点，即使另一个节点已选中");
  menu.PlacementTarget = canvas;
  requested = null;
  delete.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
  Check(requested == null, "空白画布无法删除此前的节点");
  visuals = canvas.Children.Cast<UIElement>().ToArray();
  var edgePath = visuals.OfType<System.Windows.Shapes.Path>().First();
  double widthBefore = canvas.Width, heightBefore = canvas.Height;
  double movedX = a.X + 75, movedY = a.Y + 42;
  canvas.MoveNode(a, movedX, movedY);
  var movedEdge = (System.Windows.Media.PathGeometry)edgePath.Data;
  Check(visuals.SequenceEqual(canvas.Children.Cast<UIElement>()) && canvas.Width == widthBefore && canvas.Height == heightBefore,
      "画布范围内拖动保持现有画布大小和控件");
  Check(a.X == movedX && a.Y == movedY && movedEdge.Figures[0].StartPoint ==
      new Point(movedX + FlowCanvas.NodeW / 2, movedY + FlowCanvas.NodeH), "拖动后节点保留鼠标位置，连线端点跟随");
  Console.WriteLine(fails==0?"ALL PASSED":"FAILURES="+fails);return fails;
 }
}
