namespace SoulLink.TaskEdit
{
    internal static partial class TaskEditStatic
    {
        private const string TaskDragJs = """
'use strict';
(function (TE) {
  function scrollContainer(element) {
    for (var parent = element.parentElement; parent; parent = parent.parentElement) {
      if (/auto|scroll/.test(getComputedStyle(parent).overflowY) && parent.scrollHeight > parent.clientHeight) return parent;
    }
    return null;
  }

  TE.bindTaskDrag = function (list, rowSelector, onMove) {
    var drag = null;
    var frame = 0;
    var rows = function () { return TE.$$(rowSelector, list); };

    function update() {
      if (!drag.ghost) return;
      drag.ghost.style.top = (drag.y - drag.offset) + 'px';
      var hovered = document.elementFromPoint(drag.hitX, drag.y)?.closest(rowSelector);
      if (!hovered || !list.contains(hovered)) {
        var candidates = rows();
        var first = candidates[0], last = candidates[candidates.length - 1];
        if (first && drag.y < first.getBoundingClientRect().top) hovered = first;
        else if (last && drag.y > last.getBoundingClientRect().bottom) hovered = last;
      }
      if (drag.target) drag.target.classList.remove('drop-before', 'drop-after');
      drag.target = hovered && hovered !== drag.row && list.contains(hovered) ? hovered : null;
      if (!drag.target) return;
      var box = drag.target.getBoundingClientRect();
      drag.after = drag.y >= box.top + box.height / 2;
      drag.target.classList.add(drag.after ? 'drop-after' : 'drop-before');
    }

    function step() {
      if (!drag || !drag.ghost) { frame = 0; return; }
      if (!list.isConnected) { finish({ pointerId: drag.id }, false); return; }
      var scroller = drag.scroller;
      if (scroller) {
        var box = scroller.getBoundingClientRect();
        if (drag.y < box.top + 42) scroller.scrollTop -= 12;
        else if (drag.y > box.bottom - 42) scroller.scrollTop += 12;
      }
      update();
      frame = requestAnimationFrame(step);
    }

    list.addEventListener('pointerdown', function (e) {
      var handle = e.target.closest('[data-drag-handle]');
      var row = handle?.closest(rowSelector);
      if (!row || !list.contains(row) || handle.disabled || !e.isPrimary || e.button !== 0) return;
      var box = row.getBoundingClientRect();
      drag = {
        id: e.pointerId, row: row, downX: e.clientX, downY: e.clientY,
        hitX: box.left + box.width / 2, offset: e.clientY - box.top,
        scroller: scrollContainer(row)
      };
      list.setPointerCapture(e.pointerId);
    });
    list.addEventListener('pointermove', function (e) {
      if (!drag || drag.id !== e.pointerId) return;
      drag.y = e.clientY;
      if (!drag.ghost) {
        if (Math.hypot(e.clientX - drag.downX, e.clientY - drag.downY) < 6) return;
        var box = drag.row.getBoundingClientRect();
        var ghost = drag.row.cloneNode(true);
        ghost.classList.add('task-drag-ghost');
        ghost.classList.remove('dragging', 'drop-before', 'drop-after');
        ghost.style.left = box.left + 'px';
        ghost.style.width = box.width + 'px';
        ghost.setAttribute('aria-hidden', 'true');
        ghost.inert = true;
        ghost.removeAttribute('id');
        TE.$$('[id]', ghost).forEach(function (child) { child.removeAttribute('id'); });
        document.body.appendChild(ghost);
        drag.ghost = ghost;
        drag.row.classList.add('dragging');
        frame = requestAnimationFrame(step);
      }
      update();
      e.preventDefault();
    });

    function finish(e, commit) {
      if (!drag || drag.id !== e.pointerId) return;
      var state = drag;
      drag = null;
      if (frame) cancelAnimationFrame(frame);
      frame = 0;
      state.ghost?.remove();
      state.row.classList.remove('dragging');
      state.target?.classList.remove('drop-before', 'drop-after');
      if (list.hasPointerCapture(e.pointerId)) list.releasePointerCapture(e.pointerId);
      if (!commit || !state.ghost || !state.target) return;
      var items = rows();
      var from = items.indexOf(state.row), target = items.indexOf(state.target);
      if (from < 0 || target < 0) return;
      var to = target + (state.after ? 1 : 0) - (from < target ? 1 : 0);
      if (to !== from) onMove(from, to);
    }
    list.addEventListener('pointerup', function (e) { finish(e, true); });
    list.addEventListener('pointercancel', function (e) { finish(e, false); });
    list.addEventListener('lostpointercapture', function (e) { finish(e, false); });

    list.addEventListener('keydown', function (e) {
      var handle = e.target.closest('[data-drag-handle]');
      var row = handle?.closest(rowSelector);
      if (!row || (e.key !== 'ArrowUp' && e.key !== 'ArrowDown')) return;
      var items = rows();
      var from = items.indexOf(row);
      var to = from + (e.key === 'ArrowUp' ? -1 : 1);
      if (from < 0 || to < 0 || to >= items.length) return;
      e.preventDefault();
      var candidates = list.parentElement;
      onMove(from, to);
      var handles = TE.$$(rowSelector + ' [data-drag-handle]', list.isConnected ? list : candidates);
      handles[to]?.focus();
    });
  };

  TE.bindTaskMenuPress = function (list, rowSelector, open) {
    var press;
    var consumed = false;
    function cancel() {
      if (press) clearTimeout(press.timer);
      press = null;
    }
    list.addEventListener('pointerdown', function (e) {
      consumed = false;
      cancel();
      if (e.pointerType !== 'touch' || !e.isPrimary ||
          e.target.closest('button:not([data-group-select]),input,label,select,textarea,a')) return;
      var row = e.target.closest(rowSelector);
      if (!row) return;
      press = { x: e.clientX, y: e.clientY, timer: setTimeout(function () {
        if (!row.isConnected) return;
        consumed = true;
        open(row, press.x, press.y);
        cancel();
      }, 480) };
    });
    list.addEventListener('pointermove', function (e) {
      if (press && Math.hypot(e.clientX - press.x, e.clientY - press.y) > 10) cancel();
    });
    list.addEventListener('pointerup', cancel);
    list.addEventListener('pointercancel', cancel);
    list.addEventListener('contextmenu', function (e) {
      if (!press && !consumed) return;
      if (press) {
        var row = e.target.closest(rowSelector);
        if (row) open(row, press.x, press.y);
        cancel();
        consumed = true;
      }
      e.preventDefault();
      e.stopImmediatePropagation();
    }, true);
    list.addEventListener('click', function (e) {
      if (!consumed) return;
      consumed = false;
      e.preventDefault();
      e.stopImmediatePropagation();
    }, true);
  };
})(window.TE);
""";
    }
}
