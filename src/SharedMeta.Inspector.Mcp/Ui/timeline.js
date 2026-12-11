import { escapeHtml, shortType, splitEntityKey, formatMs, formatTime, renderJsonTree, renderDiffList } from './json-view.js';

/**
 * Renders the SharedMeta TimeMachine Swimlane Timeline styled after SharedMeta's
 * Optimistic Execution & Deterministic Replay visual language:
 *   - Top lane:    CLIENT TIMELINE (cyan incoming requests, emerald ✓ replies & broadcasts, subscriptions)
 *   - Middle lane: SERVER TIMELINE (ORLEANS) (gold-bordered authoritative executions, triggers, inits)
 *   - Bottom lane: CROSS-ENTITY TIMELINE (outgoing call_sent & incoming cross-entity hops, shown when present)
 *   - Left card:   Event & State Inspector card with golden header, causal link highlighting & state diff
 *
 * Supports:
 *   - Collapsing consecutive repeated methods (both within a sequence and across adjacent identical
 *     sequences) into a single bubble with a `×N` count chip; clicking expands them cleanly in place.
 *   - Compact `✓` Verified & Synced badge directly on server method pills to keep the Client lane clean.
 *   - Per-column dynamic sizing so pills never overlap even when dense or expanded.
 */
export class TimelineView {
  constructor({ canvasEl, cardEl, scrubberEl, callbacks }) {
    this.canvasEl = canvasEl;
    this.cardEl = cardEl;
    this.scrubberEl = scrubberEl;
    this.callbacks = callbacks;

    this.entityKey = '';
    this.events = [];
    this.groups = [];
    this.selectedEventKey = null;
    this.selectedRole = 'event'; // 'event' | 'cross-in'
    this._resolvedCaller = null; // { status, callerEv, sourceEv }
    this.activeCardTab = 'payload'; // 'payload' | 'diff' | 'state' | 'meta'
    this.zoom = 'normal'; // 'compact' | 'normal' | 'detailed'
    this.groupRepeats = true;
    this.compactVerified = true;
    this.expandedRuns = new Set();
    this._stateCache = new Map(); // seq -> { state, actualSeq, isExact }
    this._callCache = new Map(); // callId -> callTree
    this._dragPan = null;
  }

  setZoom(zoom) {
    this.zoom = zoom;
    this.render({ preserveScroll: true });
  }

  setGroupRepeats(enabled) {
    this.groupRepeats = Boolean(enabled);
    if (!this.groupRepeats) this.expandedRuns.clear();
    this.render({ preserveScroll: true });
  }

  setCompactVerified(enabled) {
    this.compactVerified = Boolean(enabled);
    this.render({ preserveScroll: true });
  }

  setData(entityKey, events) {
    const entityChanged = entityKey !== this.entityKey;
    this.entityKey = entityKey;
    this.events = Array.isArray(events) ? events : [];
    this._stateCache.clear();
    this._callCache.clear();
    if (entityChanged) {
      this.expandedRuns.clear();
      this.selectedRole = 'event';
      this._resolvedCaller = null;
    }

    // Seed local state cache from captured Full-level events
    for (const ev of this.events) {
      if (ev.state !== undefined && ev.state !== null) {
        this._stateCache.set(ev.entitySequence, {
          state: ev.state,
          actualSeq: ev.entitySequence,
          isExact: true,
        });
      }
    }

    this.groups = groupEventsIntoColumns(this.events);

    // Keep previous selection if still present, else select newest primary event
    const stillExists = this.selectedEventKey && this.events.some(e => eventUid(e) === this.selectedEventKey);
    if (!stillExists) {
      const lastPrimary = [...this.events].reverse().find(e => e.kind === 'call_completed') || this.events[this.events.length - 1];
      this.selectedEventKey = lastPrimary ? eventUid(lastPrimary) : null;
    }

    this.render({ preserveScroll: !entityChanged });
  }

  selectEvent(ev) {
    this.selectedEventKey = ev ? eventUid(ev) : null;
    this.selectedRole = 'event';
    this._resolvedCaller = null;
    this._applySelectionStyles();
    this._renderCard();
    this._renderScrubber();
    if (this.callbacks.onSelectEvent) this.callbacks.onSelectEvent(ev);
  }

  async selectIncomingCaller(ev) {
    if (!ev) return;
    const uid = eventUid(ev);
    this.selectedEventKey = uid;
    this.selectedRole = 'cross-in';
    this._resolvedCaller = { status: 'loading', callerEv: null, sourceEv: ev };
    this._applySelectionStyles();
    this._renderCard();
    this._renderScrubber();

    if (!ev.callId || !this.callbacks.fetchCall) {
      this._resolvedCaller = { status: 'missing', callerEv: null, sourceEv: ev };
      this._renderCard();
      return;
    }

    try {
      let tree = this._callCache.get(ev.callId);
      if (!tree) {
        tree = await this.callbacks.fetchCall(ev.callId);
        if (tree) this._callCache.set(ev.callId, tree);
      }
      // Guard against user clicking another pill while fetch was in flight
      if (this.selectedRole !== 'cross-in' || this.selectedEventKey !== uid) return;
      const callerEv = findCallerEventInTree(tree, ev);
      this._resolvedCaller = {
        status: callerEv ? 'found' : 'missing',
        callerEv,
        sourceEv: ev,
      };
      this._renderCard();
    } catch {
      if (this.selectedRole !== 'cross-in' || this.selectedEventKey !== uid) return;
      this._resolvedCaller = { status: 'missing', callerEv: null, sourceEv: ev };
      this._renderCard();
    }
  }

  selectGroupIndex(index, hint = null) {
    const group = this.groups[index];
    if (!group) return;
    let target = null;
    if (hint) {
      if (hint.spanId) {
        target = group.serverEvents.find(e => e.spanId === hint.spanId)
          || group.allEvents.find(e => e.spanId === hint.spanId && e.kind === 'call_completed')
          || group.allEvents.find(e => e.spanId === hint.spanId);
      }
      if (!target && hint.callId) {
        target = group.serverEvents.find(e => e.callId === hint.callId && e.callKind !== 'init')
          || group.serverEvents.find(e => e.callId === hint.callId);
      }
    }
    if (!target) {
      target = group.serverEvents.find(e => e.callKind !== 'init' && e.callKind !== 'server_service')
        || group.serverEvents.find(e => e.callKind !== 'init')
        || group.serverEvents[0]
        || group.allEvents[0];
    }
    if (target) {
      this.selectEvent(target);
      const colEl = this.canvasEl.querySelector(`[data-raw-indices~="${group.index}"]`);
      if (colEl) colEl.scrollIntoView({ behavior: 'smooth', inline: 'center', block: 'nearest' });
    }
  }

  selectSequence(seq, hint = null) {
    if (hint) {
      const byHint = this.groups.findIndex(g =>
        (hint.spanId && g.allEvents.some(e => e.spanId === hint.spanId))
        || (hint.callId && g.serverEvents.some(e => e.callId === hint.callId)));
      if (byHint >= 0) {
        this.selectGroupIndex(byHint, hint);
        return;
      }
    }
    const idx = this.groups.findIndex(g => g.seq === seq && g.serverEvents.length > 0);
    const fallback = idx >= 0 ? idx : this.groups.findIndex(g => g.seq === seq);
    if (fallback >= 0) this.selectGroupIndex(fallback, hint);
  }

  render({ preserveScroll = false } = {}) {
    const prevScroll = preserveScroll ? (this.canvasEl.querySelector('#tl-viewport')?.scrollLeft ?? null) : null;
    this._renderCanvas();
    if (prevScroll !== null) {
      const vp = this.canvasEl.querySelector('#tl-viewport');
      if (vp) vp.scrollLeft = prevScroll;
    }
    this._renderCard();
    this._renderScrubber();
  }

  _getSelectedEvent() {
    return this.events.find(e => eventUid(e) === this.selectedEventKey) || null;
  }

  _expandRun(keys, focusEv) {
    for (const k of keys) {
      if (k) this.expandedRuns.add(k);
    }
    if (focusEv) this.selectedEventKey = eventUid(focusEv);
    this.render({ preserveScroll: true });
    if (focusEv) {
      const selEl = this.canvasEl.querySelector(`.tl-pill[data-event-uid="${CSS.escape(eventUid(focusEv))}"]`);
      if (selEl) selEl.scrollIntoView({ behavior: 'smooth', inline: 'center', block: 'nearest' });
      if (this.callbacks.onSelectEvent) this.callbacks.onSelectEvent(focusEv);
    }
  }

  _collapseRun(keys) {
    for (const k of keys) {
      if (k) this.expandedRuns.delete(k);
    }
    this.render({ preserveScroll: true });
  }

  _renderCanvas() {
    const el = this.canvasEl;
    if (!this.entityKey) {
      el.innerHTML = `
        <div class="tl-empty">
          <div class="tl-empty-art">
            <div class="tl-demo-lane tl-demo-client">CLIENT TIMELINE</div>
            <div class="tl-demo-pills">
              <span class="pill pill-client">Run Locally (0 ms)</span>
              <span class="tl-demo-dash">⇢</span>
              <span class="pill pill-server">Authoritative + Record</span>
              <span class="tl-demo-dash tl-demo-dash-green">⇢</span>
              <span class="pill pill-verified">✓ Verified &amp; Synced</span>
            </div>
            <div class="tl-demo-lane tl-demo-server">SERVER TIMELINE (ORLEANS)</div>
          </div>
          <h3>Select an entity to inspect its TimeMachine timeline</h3>
          <p>Pick an entity from the left sidebar or top bar, or enable <strong>Watch (Full)</strong> and invoke a method to capture live operations.</p>
        </div>
      `;
      return;
    }

    if (this.events.length === 0) {
      el.innerHTML = `
        <div class="tl-empty">
          <h3>No captured events yet for <code>${escapeHtml(shortType(this.entityKey))}</code></h3>
          <p>Capture is off by default. Click <strong>Watch (Full)</strong> above, then run an action on the client or via <strong>Methods &amp; Invoke</strong>.</p>
        </div>
      `;
      return;
    }

    const displayCols = buildDisplayColumns(this.groups, this.groupRepeats, this.expandedRuns);
    const hasCross = displayCols.some(c => c.crossEvents.length > 0 || c.serverEntries.some(e => e.incomingCross != null));

    const slotW = this.zoom === 'compact' ? 196 : this.zoom === 'detailed' ? 256 : 222;
    const baseColWidth = this.zoom === 'compact' ? 236 : this.zoom === 'detailed' ? 320 : 272;
    const padLeft = 212;
    const padRight = 64;

    const clientY = 76;
    const serverY = 214;
    const crossY = 340;
    const totalHeight = hasCross ? 416 : 300;

    const nodes = [];
    const edges = [];
    const seqLines = [];
    const brackets = [];
    const collapseChips = [];

    let cursorX = padLeft;

    displayCols.forEach((col, colIdx) => {
      // Build visible server items for this column (each entry is a single event or collapsed run)
      const serverItems = [];
      const expandedGroupsInCol = new Map(); // runKey -> { indices, count, keys }

      col.serverEntries.forEach(entry => {
        if (entry.isCollapsed) {
          serverItems.push(entry);
        } else if (entry.events.length > 1) {
          const startIdx = serverItems.length;
          entry.events.forEach(ev => {
            serverItems.push({
              isCollapsed: false,
              events: [ev],
              rep: ev,
              replies: entry.replyMap.get(eventUid(ev)) || [],
              rpcOrigin: ev.callKind === 'rpc' ? ev : null,
              incomingCross: ev.callerEntity ? ev : null,
              parentRunKeys: entry.collapseKeys,
            });
          });
          if (entry.expandedRunKey) {
            expandedGroupsInCol.set(entry.expandedRunKey, {
              startIdx,
              endIdx: serverItems.length - 1,
              count: entry.events.length,
              collapseKeys: entry.collapseKeys,
            });
          }
        } else {
          serverItems.push(entry);
        }
      });

      // Collapse consecutive identical broadcasts & cross-entity calls within the column if groupRepeats is ON
      const broadcastItems = collapseSimpleEvents(col.broadcastEvents, this.groupRepeats, ev =>
        `bcast|${ev.service || ''}|${ev.method || ''}`);
      const crossOutItems = collapseSimpleEvents(col.crossEvents, this.groupRepeats, ev =>
        `xout|${ev.targetEntity || ''}|${ev.service || ''}|${ev.method || ''}|${ev.result || ''}`);

      // Unmatched client replies (e.g. rejected before grain dispatch)
      const unmatchedReplyItems = collapseSimpleEvents(col.unmatchedReplies, this.groupRepeats, ev =>
        `urep|${ev.service || ''}|${ev.method || ''}|${ev.callerId || ''}|${ev.result || ''}`);

      const subItems = col.clientSubEvents;

      // Determine how many client-lane items will sit side-by-side in this column
      let clientLaneSlots = subItems.length + broadcastItems.length + unmatchedReplyItems.length;
      serverItems.forEach(item => {
        if (item.rpcOrigin) clientLaneSlots++;
        if (!this.compactVerified && item.replies.length > 0) clientLaneSlots++;
      });

      const incomingCrossCount = serverItems.filter(i => i.incomingCross).length;
      const crossLaneSlots = incomingCrossCount + crossOutItems.length;

      const maxSlots = Math.max(1, serverItems.length, clientLaneSlots, crossLaneSlots);
      const colWidth = Math.max(baseColWidth, maxSlots * slotW + 44);
      const colX = cursorX;
      const colCenterX = colX + colWidth * 0.5;

      seqLines.push({
        x: colX + 10,
        label: col.seqLabel,
        idx: colIdx,
        rawIndices: col.rawIndices.join(' '),
        hasState: col.hasState,
        width: col.seqLabel.length > 6 ? Math.min(126, col.seqLabel.length * 7.8 + 20) : 52,
      });

      // Position server items evenly across the column
      const serverNodes = [];
      const sCount = serverItems.length;
      const sSpanW = sCount * slotW;
      const sStartX = colX + (colWidth - sSpanW) * 0.5 + slotW * 0.5;

      serverItems.forEach((item, sIdx) => {
        const ev = item.rep;
        const nx = sCount === 1 ? colCenterX : sStartX + sIdx * slotW;
        const ny = serverY + (ev.callKind === 'trigger' || ev.callKind === 'nested' || ev.callKind === 'server_service' ? 26 : 0);

        const count = item.events.length;
        const hasState = item.events.some(e => e.state !== undefined && e.state !== null);
        const allUids = item.events.map(eventUid);
        const allCallIds = item.events.map(e => e.callId).filter(Boolean);
        const allSpanIds = item.events.map(e => e.spanId).filter(Boolean);

        // Compact Verified badge attached directly to the server pill
        let verifiedBadge = null;
        if (this.compactVerified && item.replies.length > 0) {
          const anyErr = item.replies.some(r => r.result && r.result !== 'success');
          const firstReply = item.replies[0];
          const avgDur = avgDuration(item.replies);
          const who = firstReply.callerId ? `player:${firstReply.callerId}` : 'client';
          verifiedBadge = {
            ev: firstReply,
            uid: eventUid(firstReply),
            allUids: item.replies.map(eventUid),
            count: item.replies.length,
            isError: anyErr,
            title: anyErr
              ? `✗ ${firstReply.result} · ${who} (${formatMs(avgDur)})`
              : `✓ Verified & Synced${item.replies.length > 1 ? ` ×${item.replies.length}` : ''} · ${who} (${formatMs(avgDur)})`,
          };
        }

        const node = {
          id: `s-${colIdx}-${sIdx}`,
          ev,
          allUids,
          allCallIds,
          allSpanIds,
          callId: ev.callId || '',
          x: nx,
          y: ny,
          lane: 'server',
          variant: classifyServerVariant(ev),
          title: serverPillTitle(ev),
          subtitle: count > 1
            ? collapsedSubtitle(item.events, this.zoom)
            : serverPillSubtitle(ev, this.zoom),
          hasState,
          count,
          isCollapsed: item.isCollapsed,
          expandKeys: item.isCollapsed ? item.expandKeys : null,
          verifiedBadge,
        };
        nodes.push(node);
        serverNodes.push({ node, item });
      });

      // Draw expanded run brackets & floating collapse chips for within-column expanded runs
      for (const [, info] of expandedGroupsInCol.entries()) {
        const firstNode = serverNodes[info.startIdx]?.node;
        const lastNode = serverNodes[info.endIdx]?.node;
        if (firstNode && lastNode) {
          const padX = slotW * 0.48;
          const bx = firstNode.x - padX;
          const bw = (lastNode.x - firstNode.x) + padX * 2;
          brackets.push({ x: bx, y: serverY - 38, width: bw, height: 80 });
          collapseChips.push({
            x: (firstNode.x + lastNode.x) / 2,
            y: serverY - 46,
            count: info.count,
            collapseKeys: info.collapseKeys,
          });
        }
      }

      // Chain triggers / nested / server_service / init within server lane using parentSpanId when available
      for (let i = 1; i < serverNodes.length; i++) {
        const prev = serverNodes[i - 1].node;
        const cur = serverNodes[i].node;
        const isChild = cur.ev.callKind === 'trigger' || cur.ev.callKind === 'nested' || cur.ev.callKind === 'server_service';
        const isInitChain = prev.ev.callKind === 'init';
        if (isChild || isInitChain) {
          const parentNode = (isChild && cur.ev.parentSpanId
            ? serverNodes.find(s => s.node !== cur && s.node.allSpanIds.includes(cur.ev.parentSpanId))?.node
            : null) || prev;
          edges.push({
            from: parentNode,
            to: cur,
            color: cur.ev.callKind === 'server_service' ? '#2dd4bf' : '#a78bfa',
            callId: cur.callId || parentNode.callId,
            dashed: true,
          });
        }
      }

      const primaryServer = serverNodes.find(s =>
        s.node.ev.callKind !== 'init'
        && s.node.ev.callKind !== 'trigger'
        && s.node.ev.callKind !== 'server_service')?.node
        || serverNodes[0]?.node || null;

      // Match a side-lane event (broadcast / outgoing call_sent) to the exact server pill that produced it
      const findOwnerServer = (ev) =>
        (ev.spanId && serverNodes.find(s => s.node.allSpanIds.includes(ev.spanId))?.node)
        || (ev.parentSpanId && serverNodes.find(s => s.node.allSpanIds.includes(ev.parentSpanId))?.node)
        || (ev.callId && serverNodes.find(s => s.node.allCallIds.includes(ev.callId) && s.node.ev.callKind !== 'init')?.node)
        || (ev.callId && serverNodes.find(s => s.node.allCallIds.includes(ev.callId))?.node)
        || primaryServer;

      // Collect client-lane nodes to lay out cleanly with zero overlap
      const clientSpecs = [];

      serverNodes.forEach(({ node: sNode, item }) => {
        if (item.rpcOrigin) {
          clientSpecs.push({
            id: `c-in-${sNode.id}`,
            role: 'client-in',
            ev: item.rpcOrigin,
            allUids: item.events.map(eventUid),
            allCallIds: item.events.map(e => e.callId).filter(Boolean),
            callId: item.rpcOrigin.callId || '',
            variant: 'client-call',
            title: clientCallTitle(item.rpcOrigin),
            subtitle: item.rpcOrigin.callerId ? `player:${item.rpcOrigin.callerId}` : 'client rpc',
            count: item.isCollapsed ? item.events.length : 1,
            isCollapsed: item.isCollapsed,
            expandKeys: item.isCollapsed ? item.expandKeys : null,
            connectTo: sNode,
            edgeColor: '#5bc0eb',
            direction: 'in',
          });
        }

        if (!this.compactVerified && item.replies.length > 0) {
          const rep = item.replies[0];
          const anyErr = item.replies.some(r => r.result && r.result !== 'success');
          clientSpecs.push({
            id: `c-rep-${sNode.id}`,
            ev: rep,
            allUids: item.replies.map(eventUid),
            allCallIds: item.replies.map(r => r.callId).filter(Boolean),
            callId: rep.callId || sNode.callId,
            variant: anyErr ? 'error' : 'verified',
            title: clientOutTitle(rep),
            subtitle: item.replies.length > 1
              ? `${rep.callerId ? 'player:' + rep.callerId + ' · ' : ''}${formatMs(avgDuration(item.replies))} avg`
              : clientOutSubtitle(rep),
            count: item.replies.length,
            isCollapsed: item.replies.length > 1,
            expandKeys: item.isCollapsed ? item.expandKeys : null,
            connectTo: sNode,
            edgeColor: anyErr ? '#f87171' : '#34d399',
            direction: 'out',
          });
        }
      });

      // Subscriptions
      subItems.forEach((ev, cIdx) => {
        clientSpecs.push({
          id: `c-sub-${colIdx}-${cIdx}`,
          ev,
          allUids: [eventUid(ev)],
          allCallIds: ev.callId ? [ev.callId] : [],
          callId: ev.callId || '',
          variant: ev.result && ev.result !== 'success' ? 'error' : 'client-sub',
          title: formatSubKind(ev.kind),
          subtitle: ev.targetPlayer || ev.callerId || '',
          count: 1,
          isCollapsed: false,
          connectTo: primaryServer,
          edgeColor: '#5bc0eb',
          direction: 'in',
        });
      });

      // Broadcasts
      broadcastItems.forEach((bItem, bIdx) => {
        const ev = bItem.rep;
        const ownerServer = findOwnerServer(ev);
        const totalSubs = bItem.events.reduce((sum, e) => sum + (e.subscriberCount ?? (e.targetPlayers?.length || 1)), 0);
        clientSpecs.push({
          id: `c-bcast-${colIdx}-${bIdx}`,
          ev,
          allUids: bItem.events.map(eventUid),
          allCallIds: bItem.events.map(e => e.callId).filter(Boolean),
          callId: ev.callId || ownerServer?.callId || '',
          variant: 'broadcast',
          title: bItem.events.length > 1 ? `📡 Broadcast` : `📡 Broadcast ×${totalSubs}`,
          subtitle: ev.method || 'subscribers',
          count: bItem.events.length > 1 ? bItem.events.length : 1,
          isCollapsed: bItem.events.length > 1,
          connectTo: ownerServer,
          edgeColor: '#34d399',
          direction: 'out',
        });
      });

      // Unmatched client replies (e.g. rejected before grain)
      unmatchedReplyItems.forEach((uItem, uIdx) => {
        const ev = uItem.rep;
        const isErr = ev.result && ev.result !== 'success';
        clientSpecs.push({
          id: `c-unm-${colIdx}-${uIdx}`,
          ev,
          allUids: uItem.events.map(eventUid),
          allCallIds: uItem.events.map(e => e.callId).filter(Boolean),
          callId: ev.callId || '',
          variant: isErr ? 'error' : 'verified',
          title: clientOutTitle(ev),
          subtitle: clientOutSubtitle(ev),
          count: uItem.events.length,
          isCollapsed: uItem.events.length > 1,
          connectTo: primaryServer,
          edgeColor: isErr ? '#f87171' : '#34d399',
          direction: 'out',
        });
      });

      // Place client-lane nodes anchored to their connected server pill with guaranteed non-overlapping slots
      const clientXs = layoutAnchoredSpecs(clientSpecs, colX, colWidth, slotW, colCenterX);
      clientSpecs.forEach((spec, cIdx) => {
        const node = {
          ...spec,
          x: clientXs[cIdx],
          y: clientY,
          lane: 'client',
          hasState: false,
        };
        nodes.push(node);
        if (spec.connectTo) {
          edges.push({
            from: spec.direction === 'in' ? node : spec.connectTo,
            to: spec.direction === 'in' ? spec.connectTo : node,
            color: spec.edgeColor,
            callId: spec.callId || spec.connectTo.callId,
            dashed: true,
          });
        }
      });

      // Cross-entity lane (incoming callers + outgoing call_sent)
      const crossSpecs = [];
      serverNodes.forEach(({ node: sNode, item }) => {
        if (item.incomingCross) {
          crossSpecs.push({
            id: `x-in-${sNode.id}`,
            role: 'cross-in',
            ev: item.incomingCross,
            allUids: item.events.map(eventUid),
            allCallIds: item.events.map(e => e.callId).filter(Boolean),
            callId: item.incomingCross.callId || '',
            variant: 'cross-in',
            title: `${shortType(item.incomingCross.callerEntity)} →`,
            subtitle: item.incomingCross.callKind || 'cross_entity',
            count: item.isCollapsed ? item.events.length : 1,
            isCollapsed: item.isCollapsed,
            expandKeys: item.isCollapsed ? item.expandKeys : null,
            connectTo: sNode,
            edgeColor: '#f5b82e',
            direction: 'in',
          });
        }
      });

      crossOutItems.forEach((xItem, xIdx) => {
        const ev = xItem.rep;
        const isErr = xItem.events.some(e => e.result && e.result !== 'success');
        const ownerServer = findOwnerServer(ev);
        crossSpecs.push({
          id: `x-out-${colIdx}-${xIdx}`,
          role: 'event',
          ev,
          allUids: xItem.events.map(eventUid),
          allCallIds: xItem.events.map(e => e.callId).filter(Boolean),
          callId: ev.callId || ownerServer?.callId || '',
          variant: isErr ? 'error' : 'cross-out',
          title: `→ ${shortType(ev.targetEntity || '?')}`,
          subtitle: `${ev.method || ev.callKind || 'call'} (${formatMs(avgDuration(xItem.events))})`,
          count: xItem.events.length,
          isCollapsed: xItem.events.length > 1,
          connectTo: ownerServer,
          edgeColor: isErr ? '#f87171' : '#f5b82e',
          direction: 'out',
        });
      });

      const crossXs = layoutAnchoredSpecs(crossSpecs, colX, colWidth, slotW, colCenterX);
      crossSpecs.forEach((spec, xIdx) => {
        const node = {
          ...spec,
          x: crossXs[xIdx],
          y: crossY,
          lane: 'cross',
          hasState: false,
        };
        nodes.push(node);
        if (spec.connectTo) {
          edges.push({
            from: spec.direction === 'in' ? node : spec.connectTo,
            to: spec.direction === 'in' ? spec.connectTo : node,
            color: spec.edgeColor,
            callId: spec.callId || spec.connectTo.callId,
            dashed: true,
          });
        }
      });

      col._x = colX;
      col._w = colWidth;
      cursorX += colWidth;
    });

    // Add collapse chips for expanded multi-column runs (e.g. expanded #2951..#2952)
    const seenExpandedColRuns = new Map();
    for (const col of displayCols) {
      if (!col.expandedColRunKey) continue;
      const extraKeys = col.serverEntries.flatMap(e => e.collapseKeys || []);
      if (!seenExpandedColRuns.has(col.expandedColRunKey)) {
        seenExpandedColRuns.set(col.expandedColRunKey, {
          minX: col._x + 14,
          maxX: col._x + col._w - 14,
          count: col.expandedColCount,
          collapseKeys: new Set([col.expandedColRunKey, ...extraKeys]),
        });
      } else {
        const info = seenExpandedColRuns.get(col.expandedColRunKey);
        info.maxX = Math.max(info.maxX, col._x + col._w - 14);
        extraKeys.forEach(k => info.collapseKeys.add(k));
      }
    }
    for (const info of seenExpandedColRuns.values()) {
      brackets.push({ x: info.minX, y: serverY - 38, width: info.maxX - info.minX, height: 80 });
      collapseChips.push({
        x: (info.minX + info.maxX) / 2,
        y: serverY - 46,
        count: info.count,
        collapseKeys: [...info.collapseKeys],
      });
    }

    const totalWidth = Math.max(760, cursorX + padRight);
    const entityLabel = shortType(this.entityKey);

    const svgBrackets = brackets.map(b => `
      <rect class="tl-expanded-bracket" x="${b.x}" y="${b.y}" width="${b.width}" height="${b.height}" rx="14" />
    `).join('');

    const svgEdges = edges.map((edge, i) => `
      <line class="tl-edge" data-edge-idx="${i}" data-call-id="${escapeHtml(edge.callId)}"
            x1="${edge.from.x}" y1="${edge.from.y}" x2="${edge.to.x}" y2="${edge.to.y}"
            stroke="${edge.color}" stroke-width="2.2"
            ${edge.dashed ? 'stroke-dasharray="6 5"' : ''}
            stroke-linecap="round" opacity="0.82" />
    `).join('');

    const svgSeqLines = seqLines.map(s => `
      <g class="tl-seq-col" data-col-idx="${s.idx}" data-raw-indices="${escapeHtml(s.rawIndices)}">
        <line x1="${s.x}" y1="22" x2="${s.x}" y2="${totalHeight - 18}"
              stroke="rgba(99, 197, 240, 0.22)" stroke-width="1.5" stroke-dasharray="3 5" />
        <rect x="${s.x + 6}" y="12" width="${s.width}" height="20" rx="10"
              fill="${s.hasState ? 'rgba(245, 184, 46, 0.16)' : 'rgba(99, 197, 240, 0.10)'}"
              stroke="${s.hasState ? 'rgba(245, 184, 46, 0.5)' : 'rgba(99, 197, 240, 0.25)'}" stroke-width="1" />
        <text x="${s.x + 6 + s.width / 2}" y="25.5" text-anchor="middle"
              fill="${s.hasState ? '#f5b82e' : '#8ecae6'}" font-size="11" font-family="var(--font-mono)" font-weight="600">${escapeHtml(s.label)}</text>
      </g>
    `).join('');

    const railLines = `
      <line x1="194" y1="${clientY}" x2="${totalWidth - 20}" y2="${clientY}" stroke="#2a5878" stroke-width="2.5" stroke-linecap="round" />
      <line x1="194" y1="${serverY}" x2="${totalWidth - 20}" y2="${serverY}" stroke="#2a5878" stroke-width="2.5" stroke-linecap="round" />
      ${hasCross ? `<line x1="194" y1="${crossY}" x2="${totalWidth - 20}" y2="${crossY}" stroke="#2a5878" stroke-width="2" stroke-dasharray="4 4" stroke-linecap="round" />` : ''}
    `;

    const pillsHtml = nodes.map(n => {
      const uid = eventUid(n.ev);
      const stateDot = n.hasState ? `<span class="pill-state-dot" title="Full state snapshot captured"></span>` : '';
      const countBadge = n.count > 1 ? `<span class="pill-count-badge" title="Click to expand ${n.count} grouped calls">×${n.count}</span>` : '';
      const vBadge = n.verifiedBadge ? `
        <span class="pill-verified-badge ${n.verifiedBadge.isError ? 'is-error' : ''}"
              role="button" tabindex="0"
              data-reply-uid="${escapeHtml(n.verifiedBadge.uid)}"
              data-reply-uids="${escapeHtml(n.verifiedBadge.allUids.join('\n'))}"
              title="${escapeHtml(n.verifiedBadge.title)}">${n.verifiedBadge.isError ? '✗' : '✓'}${n.verifiedBadge.count > 1 ? n.verifiedBadge.count : ''}</span>
      ` : '';
      const expandAttr = n.isCollapsed && n.expandKeys?.length
        ? `data-expand-keys="${escapeHtml(JSON.stringify(n.expandKeys))}"`
        : '';
      const tooltip = n.isCollapsed && n.expandKeys?.length
        ? `${n.title} ×${n.count} — click to expand`
        : `${n.title}${n.subtitle ? ' — ' + n.subtitle : ''}`;

      return `
        <button type="button"
                class="tl-pill pill-${n.variant} ${n.isCollapsed ? 'is-collapsed' : ''}"
                data-node-role="${escapeHtml(n.role || 'event')}"
                data-event-uid="${escapeHtml(uid)}"
                data-all-uids="${escapeHtml((n.allUids || [uid]).join('\n'))}"
                data-call-id="${escapeHtml(n.callId)}"
                data-all-call-ids="${escapeHtml((n.allCallIds || []).join(' '))}"
                ${expandAttr}
                style="left:${n.x}px; top:${n.y}px;"
                title="${escapeHtml(tooltip)}">
          ${vBadge}
          <span class="tl-pill-title">${stateDot}<span class="tl-pill-name">${escapeHtml(n.title)}</span>${countBadge}</span>
          ${n.subtitle ? `<span class="tl-pill-sub">${escapeHtml(n.subtitle)}</span>` : ''}
        </button>
      `;
    }).join('');

    const collapseChipsHtml = collapseChips.map(c => `
      <button type="button" class="tl-collapse-chip"
              data-collapse-keys="${escapeHtml(JSON.stringify(c.collapseKeys))}"
              style="left:${c.x}px; top:${c.y}px;"
              title="Collapse ${c.count} repeated calls back into one bubble">
        ▴ Collapse ×${c.count}
      </button>
    `).join('');

    el.innerHTML = `
      <div class="tl-viewport" id="tl-viewport">
        <div class="tl-stage" style="width:${totalWidth}px; height:${totalHeight}px;">
          <div class="tl-lane-labels">
            <div class="tl-lane-tag tl-lane-client" style="top:${clientY - 22}px;">
              <span class="tl-lane-name">CLIENT TIMELINE</span>
              <span class="tl-lane-hint">RPC · Replies · Broadcasts</span>
            </div>
            <div class="tl-lane-tag tl-lane-server" style="top:${serverY - 22}px;">
              <span class="tl-lane-name">SERVER TIMELINE (ORLEANS)</span>
              <span class="tl-lane-hint" title="${escapeHtml(this.entityKey)}">${escapeHtml(entityLabel)}</span>
            </div>
            ${hasCross ? `
            <div class="tl-lane-tag tl-lane-cross" style="top:${crossY - 22}px;">
              <span class="tl-lane-name">CROSS-ENTITY</span>
              <span class="tl-lane-hint">Incoming &amp; Outgoing Hops</span>
            </div>` : ''}
          </div>
          <svg class="tl-svg" width="${totalWidth}" height="${totalHeight}" viewBox="0 0 ${totalWidth} ${totalHeight}">
            ${railLines}
            ${svgSeqLines}
            ${svgBrackets}
            ${svgEdges}
          </svg>
          <div class="tl-nodes">${pillsHtml}${collapseChipsHtml}</div>
        </div>
      </div>
    `;

    // Bind compact Verified ✓ badge clicks & keyboard activation
    el.querySelectorAll('.pill-verified-badge').forEach(badge => {
      const activate = (e) => {
        e.stopPropagation();
        const uid = badge.getAttribute('data-reply-uid');
        const ev = this.events.find(x => eventUid(x) === uid);
        if (ev) this.selectEvent(ev);
      };
      badge.addEventListener('click', activate);
      badge.addEventListener('keydown', (e) => {
        if (e.key === 'Enter' || e.key === ' ') {
          e.preventDefault();
          activate(e);
        }
      });
    });

    // Bind pill clicks (collapsed pills expand on click; incoming cross-entity pills inspect caller)
    el.querySelectorAll('.tl-pill').forEach(btn => {
      btn.addEventListener('click', () => {
        const uid = btn.getAttribute('data-event-uid');
        const role = btn.getAttribute('data-node-role') || 'event';
        const ev = this.events.find(e => eventUid(e) === uid);
        const expandRaw = btn.getAttribute('data-expand-keys');
        if (expandRaw) {
          try {
            const keys = JSON.parse(expandRaw);
            this._expandRun(keys, ev);
            return;
          } catch { /* fall through */ }
        }
        if (ev) {
          if (role === 'cross-in') this.selectIncomingCaller(ev);
          else this.selectEvent(ev);
        }
      });
    });

    // Bind collapse chips
    el.querySelectorAll('.tl-collapse-chip').forEach(chip => {
      chip.addEventListener('click', (e) => {
        e.stopPropagation();
        try {
          const keys = JSON.parse(chip.getAttribute('data-collapse-keys'));
          this._collapseRun(keys);
        } catch { /* ignore */ }
      });
    });

    // Enable click-drag horizontal panning on the viewport
    const viewport = el.querySelector('#tl-viewport');
    if (viewport) {
      viewport.addEventListener('mousedown', (e) => {
        if (e.target.closest('button, .pill-verified-badge')) return;
        this._dragPan = { startX: e.clientX, scrollLeft: viewport.scrollLeft };
        viewport.classList.add('is-panning');
      });
      const stopPan = () => {
        this._dragPan = null;
        viewport.classList.remove('is-panning');
      };
      viewport.addEventListener('mousemove', (e) => {
        if (!this._dragPan) return;
        viewport.scrollLeft = this._dragPan.scrollLeft - (e.clientX - this._dragPan.startX);
      });
      viewport.addEventListener('mouseup', stopPan);
      viewport.addEventListener('mouseleave', stopPan);
    }

    this._applySelectionStyles();
  }

  _applySelectionStyles() {
    const selected = this._getSelectedEvent();
    const selUid = selected ? eventUid(selected) : null;
    const selCallId = selected?.callId || null;

    this.canvasEl.querySelectorAll('.tl-pill').forEach(pill => {
      const uids = (pill.getAttribute('data-all-uids') || '').split('\n');
      const callIds = (pill.getAttribute('data-all-call-ids') || '').split(' ').filter(Boolean);
      const cid = pill.getAttribute('data-call-id');
      const role = pill.getAttribute('data-node-role') || 'event';
      const roleMatches = this.selectedRole === 'cross-in'
        ? role === 'cross-in'
        : role !== 'cross-in' && role !== 'client-in';
      const isSelected = Boolean(selUid && roleMatches && uids.includes(selUid));
      const isSameCall = Boolean(selCallId && (cid === selCallId || callIds.includes(selCallId)));
      pill.classList.toggle('is-selected', isSelected);
      pill.classList.toggle('is-related', !isSelected && isSameCall);
    });

    this.canvasEl.querySelectorAll('.pill-verified-badge').forEach(badge => {
      const uids = (badge.getAttribute('data-reply-uids') || '').split('\n');
      badge.classList.toggle('is-selected', Boolean(selUid && uids.includes(selUid)));
    });

    this.canvasEl.querySelectorAll('.tl-edge').forEach(edge => {
      const cid = edge.getAttribute('data-call-id');
      const active = selCallId && cid && cid === selCallId;
      edge.classList.toggle('is-active', Boolean(active));
      edge.setAttribute('opacity', active ? '1' : selCallId ? '0.32' : '0.82');
      edge.setAttribute('stroke-width', active ? '3.2' : '2.2');
    });
  }

  _renderScrubber() {
    const el = this.scrubberEl;
    if (!el) return;
    if (!this.groups.length) {
      el.innerHTML = '';
      return;
    }
    const activeIdx = this.selectedEventKey
      ? this.groups.findIndex(g => g.allEvents.some(e => eventUid(e) === this.selectedEventKey))
      : -1;

    el.innerHTML = `
      <div class="scrubber-bar">
        <span class="scrubber-label">TIMEMACHINE SEQ</span>
        <button type="button" class="btn btn-xs" id="scrub-prev" ${activeIdx <= 0 ? 'disabled' : ''}>◀ Prev</button>
        <div class="scrubber-pills">
          ${this.groups.map(g => {
            const subTag = g.serverEvents.length === 0 && g.clientSubEvents.length > 0 ? ' · sub' : '';
            return `
            <button type="button" class="scrub-pill ${g.index === activeIdx ? 'is-active' : ''} ${g.hasError ? 'has-error' : ''} ${g.hasState ? 'has-state' : ''}"
                    data-group-idx="${g.index}" title="Column ${g.index + 1} · Sequence #${escapeHtml(g.seq)}${g.hasState ? ' (Full State)' : ''}">
              #${escapeHtml(g.seq)}${subTag}
            </button>
          `;
          }).join('')}
        </div>
        <button type="button" class="btn btn-xs" id="scrub-next" ${activeIdx < 0 || activeIdx >= this.groups.length - 1 ? 'disabled' : ''}>Next ▶</button>
      </div>
    `;

    el.querySelectorAll('.scrub-pill').forEach(btn => {
      btn.addEventListener('click', () => this.selectGroupIndex(Number(btn.dataset.groupIdx)));
    });
    el.querySelector('#scrub-prev')?.addEventListener('click', () => {
      if (activeIdx > 0) this.selectGroupIndex(activeIdx - 1);
    });
    el.querySelector('#scrub-next')?.addEventListener('click', () => {
      if (activeIdx >= 0 && activeIdx < this.groups.length - 1) this.selectGroupIndex(activeIdx + 1);
    });
  }

  _renderCard() {
    const el = this.cardEl;
    const localEv = this._getSelectedEvent();
    if (!localEv) {
      el.innerHTML = `
        <div class="shared-card">
          <div class="shared-card-header">
            <span class="shared-card-kicker">SHARED C# · INSPECTOR</span>
          </div>
          <div class="shared-card-body shared-card-empty">
            Click any pill on the timeline to inspect its arguments, result, state snapshot, and diff.
          </div>
        </div>
      `;
      return;
    }

    // Incoming cross-entity caller pill selected: show caller entity's resolved event (via get_call)
    let ev = localEv;
    let isRemoteCaller = false;
    if (this.selectedRole === 'cross-in') {
      const info = this._resolvedCaller;
      if (!info || info.status === 'loading') {
        el.innerHTML = `
          <div class="shared-card">
            <div class="shared-card-header">
              <div class="shared-card-header-top">
                <span class="shared-card-kicker">CALLER ENTITY</span>
                <span class="shared-card-seq">loading…</span>
              </div>
              <div class="shared-card-title">${escapeHtml(shortType(localEv.callerEntity || 'Caller'))}</div>
            </div>
            <div class="shared-card-body shared-card-empty">
              Loading caller event from CallId <code>${escapeHtml((localEv.callId || '').slice(0, 12))}…</code>
            </div>
          </div>
        `;
        return;
      }
      if (info.status === 'found' && info.callerEv) {
        ev = info.callerEv;
        isRemoteCaller = true;
      } else {
        // Caller entity was not captured; show dedicated Incoming Caller summary card
        const callerKey = localEv.callerEntity || '';
        const targetMethod = localEv.service && localEv.method ? `${localEv.service}.${localEv.method}` : localEv.kind;
        el.innerHTML = `
          <div class="shared-card">
            <div class="shared-card-header">
              <div class="shared-card-header-top">
                <span class="shared-card-kicker">INCOMING CALLER</span>
                <span class="shared-card-seq">${escapeHtml(localEv.callKind || 'cross_entity')}</span>
              </div>
              <div class="shared-card-title" title="${escapeHtml(callerKey)}">${escapeHtml(shortType(callerKey))}</div>
            </div>
            <div class="shared-card-body">
              <div class="state-hint">
                The caller entity's own execution was not captured in the event store. Watch this entity or open its timeline to see its side of the call.
              </div>
              <div class="card-actions">
                ${callerKey ? `<button type="button" class="btn btn-xs btn-amber" id="card-jump-caller">Open ${escapeHtml(shortType(callerKey))}</button>` : ''}
                ${localEv.callId ? `<button type="button" class="btn btn-xs btn-cyan" id="card-open-call">Call Tree</button>` : ''}
              </div>
              <table class="meta-kv-table">
                <tr><th>CallerEntity</th><td><code>${escapeHtml(callerKey)}</code></td></tr>
                <tr><th>Called Method</th><td><code>${escapeHtml(targetMethod)}</code></td></tr>
                <tr><th>Target Entity</th><td><code>${escapeHtml(localEv.entityKey || '')}</code> (#${escapeHtml(localEv.entitySequence)})</td></tr>
                ${localEv.callId ? `<tr><th>CallId</th><td><code>${escapeHtml(localEv.callId)}</code></td></tr>` : ''}
                ${localEv.parentSpanId ? `<tr><th>Caller SpanId</th><td><code>${escapeHtml(localEv.parentSpanId)}</code></td></tr>` : ''}
              </table>
            </div>
          </div>
        `;
        el.querySelector('#card-open-call')?.addEventListener('click', () => {
          if (this.callbacks.onOpenCallTree && localEv.callId) this.callbacks.onOpenCallTree(localEv.callId);
        });
        el.querySelector('#card-jump-caller')?.addEventListener('click', () => {
          if (this.callbacks.onOpenEntity && callerKey) {
            const { stateType, entityId } = splitEntityKey(callerKey);
            this.callbacks.onOpenEntity(stateType, entityId);
          }
        });
        return;
      }
    }

    const headerTitle = ev.service && ev.method
      ? `${ev.service}.${ev.method}`
      : ev.callKind === 'init'
        ? `[MetaInit] v${ev.fromVersion ?? 0} → v${ev.toVersion ?? 0}`
        : ev.kind;

    const isErr = ev.result && ev.result !== 'success';
    const argPreview = buildSignaturePreview(ev);
    const otherEntity = isRemoteCaller
      ? ev.entityKey
      : ev.kind === 'call_sent' ? ev.targetEntity : ev.callerEntity;
    const jumpSeq = isRemoteCaller ? ev.entitySequence : null;
    const kicker = isRemoteCaller
      ? `CALLER · ${(ev.callKind || ev.kind).toUpperCase()}`
      : (ev.callKind || ev.kind).toUpperCase();

    el.innerHTML = `
      <div class="shared-card ${isErr ? 'shared-card-error' : ''}">
        <div class="shared-card-header">
          <div class="shared-card-header-top">
            <span class="shared-card-kicker">${escapeHtml(kicker)}</span>
            <span class="shared-card-seq">#${escapeHtml(ev.entitySequence)}.${escapeHtml(ev.subOrder)}</span>
          </div>
          <div class="shared-card-title" title="${escapeHtml(headerTitle)}">${escapeHtml(headerTitle)}</div>
        </div>
        <div class="shared-card-body">
          ${isRemoteCaller ? `<div class="muted-note" style="padding:0;">On caller entity <code>${escapeHtml(shortType(ev.entityKey || ''))}</code></div>` : ''}
          <div class="code-sig-box">${escapeHtml(argPreview)}</div>
          <div class="card-badges">
            <span class="badge ${isErr ? 'badge-error' : 'badge-ok'}">${isErr ? '✗ ' + escapeHtml(ev.result) : '✓ ' + escapeHtml(ev.result || 'ok')}</span>
            <span class="badge badge-neutral">${formatMs(ev.durationMs)}</span>
            ${ev.silo ? `<span class="badge badge-neutral" title="Orleans Silo">${escapeHtml(ev.silo)}</span>` : ''}
            ${ev.callerId ? `<span class="badge badge-cyan" title="Caller / Player">player:${escapeHtml(ev.callerId)}</span>` : ''}
          </div>
          ${ev.error ? `<div class="card-error-box"><strong>${escapeHtml(ev.errorKind || 'Error')}:</strong> ${escapeHtml(ev.error)}</div>` : ''}
          <div class="card-actions">
            ${ev.callId ? `<button type="button" class="btn btn-xs btn-cyan" id="card-open-call">Call Tree</button>` : ''}
            ${otherEntity ? `<button type="button" class="btn btn-xs btn-amber" id="card-jump-entity">Jump → ${escapeHtml(shortType(otherEntity))}${jumpSeq != null ? ` (#${escapeHtml(jumpSeq)})` : ''}</button>` : ''}
            ${!isRemoteCaller ? `<button type="button" class="btn btn-xs" id="card-fetch-state-at">State @ #${escapeHtml(ev.entitySequence)}</button>` : ''}
          </div>
          <div class="card-tabs">
            <button type="button" class="card-tab ${this.activeCardTab === 'payload' ? 'is-active' : ''}" data-tab="payload">Args / Result</button>
            ${!isRemoteCaller ? `<button type="button" class="card-tab ${this.activeCardTab === 'diff' ? 'is-active' : ''}" data-tab="diff">State Diff</button>` : ''}
            <button type="button" class="card-tab ${this.activeCardTab === 'state' ? 'is-active' : ''}" data-tab="state">State</button>
            <button type="button" class="card-tab ${this.activeCardTab === 'meta' ? 'is-active' : ''}" data-tab="meta">Meta</button>
          </div>
          <div class="card-tab-pane" id="card-tab-pane"></div>
        </div>
      </div>
    `;

    el.querySelectorAll('.card-tab').forEach(btn => {
      btn.addEventListener('click', () => {
        this.activeCardTab = btn.dataset.tab;
        this._renderCard();
      });
    });

    el.querySelector('#card-open-call')?.addEventListener('click', () => {
      if (this.callbacks.onOpenCallTree && ev.callId) this.callbacks.onOpenCallTree(ev.callId);
    });
    el.querySelector('#card-jump-entity')?.addEventListener('click', () => {
      if (this.callbacks.onOpenEntity && otherEntity) {
        const { stateType, entityId } = splitEntityKey(otherEntity);
        const hint = isRemoteCaller ? { spanId: ev.spanId, callId: ev.callId } : null;
        this.callbacks.onOpenEntity(stateType, entityId, jumpSeq, hint);
      }
    });
    el.querySelector('#card-fetch-state-at')?.addEventListener('click', async () => {
      const reqKey = this.entityKey;
      const reqSel = this.selectedEventKey;
      this.activeCardTab = 'state';
      await this._loadStateAt(ev.entitySequence);
      if (this.entityKey === reqKey && this.selectedEventKey === reqSel) this._renderCard();
    });

    if (isRemoteCaller && this.activeCardTab === 'diff') this.activeCardTab = 'payload';
    this._renderCardTabPane(ev, isRemoteCaller);
  }

  async _loadStateAt(seq) {
    if (!this.callbacks.fetchStateAt || !this.entityKey) return null;
    if (this._stateCache.has(seq)) return this._stateCache.get(seq);
    const reqKey = this.entityKey;
    const { stateType, entityId } = splitEntityKey(reqKey);
    try {
      const res = await this.callbacks.fetchStateAt(stateType, entityId, seq);
      if (res && this.entityKey === reqKey) {
        this._stateCache.set(seq, res);
        return res;
      }
    } catch {
      // handled silently in pane
    }
    return null;
  }

  _renderCardTabPane(ev, isRemoteCaller = false) {
    const pane = this.cardEl.querySelector('#card-tab-pane');
    if (!pane) return;

    if (this.activeCardTab === 'payload') {
      pane.innerHTML = `
        <div class="kv-section">
          <div class="kv-title">Arguments (wire)</div>
          <div class="kv-body" id="card-args-tree"></div>
        </div>
        <div class="kv-section">
          <div class="kv-title">Result Value</div>
          <div class="kv-body" id="card-result-tree"></div>
        </div>
      `;
      renderJsonTree(pane.querySelector('#card-args-tree'), ev.args, { maxDepthExpand: 3, emptyText: '(none / not captured at Args+)' });
      renderJsonTree(pane.querySelector('#card-result-tree'), ev.resultValue, { maxDepthExpand: 3, emptyText: '(void / not captured at ArgsResult+)' });
      return;
    }

    if (this.activeCardTab === 'state') {
      const cached = ev.state !== undefined && ev.state !== null
        ? { state: ev.state, actualSeq: ev.entitySequence, isExact: true }
        : (!isRemoteCaller ? this._stateCache.get(ev.entitySequence) : null);

      if (!cached) {
        if (isRemoteCaller) {
          pane.innerHTML = `<div class="state-hint">No state snapshot captured on this caller event. Open the caller entity's timeline to inspect its state history.</div>`;
          return;
        }
        pane.innerHTML = `
          <div class="state-hint">
            No inline state on this event.
            <button type="button" class="btn btn-xs btn-amber" id="btn-load-state-now">Fetch entity_state_at(#${escapeHtml(ev.entitySequence)})</button>
          </div>
        `;
        pane.querySelector('#btn-load-state-now')?.addEventListener('click', async () => {
          const reqKey = this.entityKey;
          const reqSel = this.selectedEventKey;
          pane.innerHTML = `<div class="state-hint">Loading state at #${escapeHtml(ev.entitySequence)}…</div>`;
          await this._loadStateAt(ev.entitySequence);
          if (this.entityKey === reqKey && this.selectedEventKey === reqSel) {
            this._renderCardTabPane(ev, false);
          }
        });
        return;
      }

      pane.innerHTML = `
        <div class="state-meta-row">
          <span>Snapshot @ <strong>#${escapeHtml(cached.actualSeq ?? '—')}</strong></span>
          <span class="badge ${cached.isExact ? 'badge-ok' : 'badge-amber'}">${cached.isExact ? 'exact' : 'nearest earlier'}</span>
        </div>
        ${cached.note ? `<div class="state-hint">${escapeHtml(cached.note)}</div>` : ''}
        <div class="kv-body" id="card-state-tree"></div>
      `;
      renderJsonTree(pane.querySelector('#card-state-tree'), cached.state, { maxDepthExpand: 2, emptyText: '(no state)' });
      return;
    }

    if (this.activeCardTab === 'diff') {
      const curState = ev.state ?? this._stateCache.get(ev.entitySequence)?.state;
      let prevSeq = null;
      let prevState = null;
      for (const [s, info] of [...this._stateCache.entries()].sort((a, b) => a[0] - b[0])) {
        if (s < ev.entitySequence && info.state !== null && info.state !== undefined) {
          prevSeq = s;
          prevState = info.state;
        }
      }
      pane.innerHTML = `
        <div class="state-meta-row">
          <span>Comparing <strong>${prevSeq !== null ? '#' + escapeHtml(prevSeq) : '—'}</strong> → <strong>#${escapeHtml(ev.entitySequence)}</strong></span>
          ${prevSeq === null && Number(ev.entitySequence) > 0 ? `<button type="button" class="btn btn-xs" id="btn-fetch-prev-diff">Load #${escapeHtml(Number(ev.entitySequence) - 1)}</button>` : ''}
        </div>
        <div id="card-diff-body"></div>
      `;
      renderDiffList(pane.querySelector('#card-diff-body'), prevState, curState);
      pane.querySelector('#btn-fetch-prev-diff')?.addEventListener('click', async () => {
        const reqKey = this.entityKey;
        const reqSel = this.selectedEventKey;
        await this._loadStateAt(Number(ev.entitySequence) - 1);
        if (curState === undefined) await this._loadStateAt(ev.entitySequence);
        if (this.entityKey === reqKey && this.selectedEventKey === reqSel) {
          this._renderCardTabPane(ev);
        }
      });
      return;
    }

    const metaRows = [
      ['Kind', ev.kind],
      ['CallKind', ev.callKind],
      ['Entity', ev.entityKey],
      ['Sequence', `#${ev.entitySequence} (sub ${ev.subOrder})`],
      ['CallId', ev.callId],
      ['SpanId', ev.spanId],
      ['ParentSpanId', ev.parentSpanId],
      ['StartedAt', formatTime(ev.startedAtUtc)],
      ['Duration', formatMs(ev.durationMs)],
      ['Silo', ev.silo],
      ['CallerId', ev.callerId],
      ['CallerEntity', ev.callerEntity],
      ['TargetEntity', ev.targetEntity],
      ['TargetPlayer', ev.targetPlayer],
      ['Subscribers', ev.subscriberCount != null ? `${ev.subscriberCount} (${(ev.targetPlayers || []).join(', ')})` : null],
      ['SessionId', ev.sessionId],
      ['ClientVersion', ev.clientVersion],
      ['Migration', ev.fromVersion != null ? `v${ev.fromVersion} → v${ev.toVersion}` : null],
      ['Reason', ev.reason],
    ].filter(([, v]) => v !== null && v !== undefined && v !== '');

    pane.innerHTML = `
      <table class="meta-kv-table">
        ${metaRows.map(([k, v]) => `<tr><th>${escapeHtml(k)}</th><td><code>${escapeHtml(v)}</code></td></tr>`).join('')}
      </table>
    `;
  }
}

// ── Grouping & Repeat Collapsing Helpers ─────────────────────────────────────

/**
 * Places client or cross-entity pills near their connected server pill (slightly left for incoming
 * calls, slightly right for outgoing calls) while guaranteeing `minGap = slotW` so pills never
 * overlap.
 */
function layoutAnchoredSpecs(specs, colX, colWidth, slotW, colCenterX) {
  if (specs.length === 0) return [];
  const minX = colX + slotW * 0.5;
  const maxX = colX + colWidth - slotW * 0.5;

  // Sort by desired anchor X so opposite-side pills never cross each other unnecessarily
  const indexed = specs.map((spec, origIdx) => {
    const anchor = spec.connectTo ? spec.connectTo.x : colCenterX;
    const bias = spec.direction === 'in' ? -28 : spec.direction === 'out' ? 28 : 0;
    return { origIdx, x: Math.max(minX, Math.min(maxX, anchor + bias)) };
  });
  indexed.sort((a, b) => a.x - b.x || a.origIdx - b.origIdx);

  // Forward pass: enforce minimum gap left-to-right
  for (let i = 1; i < indexed.length; i++) {
    if (indexed[i].x - indexed[i - 1].x < slotW) indexed[i].x = indexed[i - 1].x + slotW;
  }
  // If pushed past right bound, shift back and enforce gap right-to-left
  const overflow = indexed[indexed.length - 1].x - maxX;
  if (overflow > 0) {
    indexed[indexed.length - 1].x = maxX;
    for (let i = indexed.length - 2; i >= 0; i--) {
      if (indexed[i + 1].x - indexed[i].x < slotW) indexed[i].x = Math.max(minX, indexed[i + 1].x - slotW);
    }
  }
  const out = new Array(specs.length);
  for (const item of indexed) out[item.origIdx] = item.x;
  return out;
}

/** Finds the caller entity's originating event inside a `get_call` tree for an incoming cross-entity call. */
function findCallerEventInTree(tree, targetEv) {
  if (!tree) return null;
  const all = [];
  const walk = (node) => {
    if (!node) return;
    for (const e of node.events || []) all.push(e);
    for (const c of node.children || []) walk(c);
  };
  for (const r of tree.roots || []) walk(r);
  for (const e of tree.unspanned || []) all.push(e);

  const parentSpan = targetEv.parentSpanId;
  const callerKey = targetEv.callerEntity;

  return (
    all.find(e => e.kind === 'call_completed' && parentSpan && e.spanId === parentSpan && callerKey && e.entityKey === callerKey)
    || all.find(e => e.kind === 'call_completed' && parentSpan && e.spanId === parentSpan)
    || all.find(e => e.kind === 'call_sent' && parentSpan && e.spanId === parentSpan && e.targetEntity === targetEv.entityKey)
    || all.find(e => e.kind === 'call_completed' && callerKey && e.entityKey === callerKey)
    || null
  );
}

function eventUid(e) {
  return `${e.id ?? ''}|${e.kind}|${e.entitySequence}|${e.subOrder}|${e.spanId ?? ''}|${e.startedAtUtc ?? ''}`;
}

function repeatSignature(ev) {
  const isErr = ev.result && ev.result !== 'success' ? ev.result : 'ok';
  return `${ev.callKind || ev.kind}|${ev.service || ''}|${ev.method || ''}|${ev.callerEntity || ''}|${isErr}`;
}

function groupEventsIntoColumns(events) {
  const bySeq = new Map();
  const order = [];

  for (const ev of events) {
    const seq = ev.entitySequence ?? 0;
    const key = (ev.kind === 'subscribed' || ev.kind === 'reclaimed' || ev.kind === 'unsubscribed')
      ? `sub:${ev.id}:${seq}`
      : `seq:${seq}`;
    if (!bySeq.has(key)) {
      const g = {
        index: order.length,
        seq,
        allEvents: [],
        serverEvents: [],
        clientReplies: [],
        broadcastEvents: [],
        clientSubEvents: [],
        crossEvents: [],
        hasState: false,
        hasError: false,
      };
      bySeq.set(key, g);
      order.push(g);
    }
    const g = bySeq.get(key);
    g.allEvents.push(ev);
    if (ev.state !== undefined && ev.state !== null) g.hasState = true;
    if (ev.result && ev.result !== 'success') g.hasError = true;

    switch (ev.kind) {
      case 'call_completed':
        g.serverEvents.push(ev);
        break;
      case 'call_sent':
        g.crossEvents.push(ev);
        break;
      case 'client_responded':
        g.clientReplies.push(ev);
        break;
      case 'broadcast_sent':
        g.broadcastEvents.push(ev);
        break;
      case 'subscribed':
      case 'reclaimed':
      case 'unsubscribed':
        g.clientSubEvents.push(ev);
        break;
      default:
        g.serverEvents.push(ev);
        break;
    }
  }

  return order;
}

/**
 * Matches each `client_responded` to its `call_completed` event (by `callId`, falling back to
 * service+method when `callId` is absent), returning a map `eventUid -> replies[]` plus any
 * unmatched replies (such as pre-grain rejections).
 */
function matchRepliesToServerEvents(serverEvents, clientReplies) {
  const replyMap = new Map(); // serverEvUid -> reply[]
  const byCallId = new Map();
  // Prefer the actual client-facing dispatch (rpc/query/signal) over [MetaInit]/trigger/server_service
  for (const ev of serverEvents) {
    if (!ev.callId) continue;
    const existing = byCallId.get(ev.callId);
    const isClientFacing = ev.callKind === 'rpc' || ev.callKind === 'query' || ev.callKind === 'signal';
    if (!existing || (isClientFacing && existing.callKind !== 'rpc' && existing.callKind !== 'query' && existing.callKind !== 'signal')) {
      byCallId.set(ev.callId, ev);
    }
  }
  const unmatched = [];
  for (const rep of clientReplies) {
    let target = rep.callId ? byCallId.get(rep.callId) : null;
    if (!target) {
      target = serverEvents.find(se => se.service === rep.service && se.method === rep.method && !replyMap.has(eventUid(se)))
        || serverEvents.find(se => se.service === rep.service && se.method === rep.method);
    }
    if (target) {
      const uid = eventUid(target);
      if (!replyMap.has(uid)) replyMap.set(uid, []);
      replyMap.get(uid).push(rep);
    } else {
      unmatched.push(rep);
    }
  }
  return { replyMap, unmatched };
}

/** Returns the single homogeneous repeatSignature of a sequence group if eligible for cross-column merge, else null. */
function homogeneousColumnSignature(g) {
  if (g.serverEvents.length === 0 || g.crossEvents.length > 0 || g.clientSubEvents.length > 0) return null;
  const sig = repeatSignature(g.serverEvents[0]);
  for (let i = 1; i < g.serverEvents.length; i++) {
    if (repeatSignature(g.serverEvents[i]) !== sig) return null;
  }
  return sig;
}

function buildDisplayColumns(groups, groupRepeats, expandedRuns) {
  const result = [];
  let i = 0;

  while (i < groups.length) {
    // Check if adjacent homogeneous columns can merge into one multi-seq repeat column
    const sig = groupRepeats ? homogeneousColumnSignature(groups[i]) : null;
    if (sig !== null) {
      let j = i + 1;
      while (j < groups.length && homogeneousColumnSignature(groups[j]) === sig) j++;

      if (j - i > 1) {
        const slice = groups.slice(i, j);
        // Key by start seq + sig (not end seq) so live updates appending to the same run keep it expanded
        const colRunKey = `colrun:${slice[0].seq}:${sig}`;
        const totalServerCount = slice.reduce((n, g) => n + g.serverEvents.length, 0);

        if (!expandedRuns.has(colRunKey)) {
          // Merge all adjacent identical columns into one crisp column
          const mergedServer = slice.flatMap(g => g.serverEvents);
          const mergedReplies = slice.flatMap(g => g.clientReplies);
          const mergedBroadcasts = slice.flatMap(g => g.broadcastEvents);
          const { replyMap, unmatched } = matchRepliesToServerEvents(mergedServer, mergedReplies);
          const firstSeq = slice[0].seq;
          const lastSeq = slice[slice.length - 1].seq;
          const innerRunKey = `run:${firstSeq}:${mergedServer[0].subOrder}:${sig}:0`;
          const allReplies = mergedServer.flatMap(e => replyMap.get(eventUid(e)) || []);

          result.push({
            seqLabel: firstSeq === lastSeq ? `#${firstSeq}` : `#${firstSeq}–#${lastSeq}`,
            rawIndices: slice.map(g => g.index),
            hasState: slice.some(g => g.hasState),
            serverEntries: [{
              isCollapsed: true,
              events: mergedServer,
              rep: mergedServer[0],
              replies: allReplies,
              rpcOrigin: mergedServer[0].callKind === 'rpc' ? mergedServer[0] : null,
              incomingCross: mergedServer[0].callerEntity ? mergedServer[0] : null,
              expandKeys: [colRunKey, innerRunKey],
              replyMap,
            }],
            broadcastEvents: mergedBroadcasts,
            clientSubEvents: [],
            crossEvents: [],
            unmatchedReplies: unmatched,
          });
          i = j;
          continue;
        }

        // Expanded multi-column run: emit each column normally (with its own events also expanded)
        for (const g of slice) {
          const col = buildSingleColumn(g, groupRepeats, expandedRuns, colRunKey);
          col.expandedColRunKey = colRunKey;
          col.expandedColCount = totalServerCount;
          result.push(col);
        }
        i = j;
        continue;
      }
    }

    result.push(buildSingleColumn(groups[i], groupRepeats, expandedRuns, null));
    i++;
  }

  return result;
}

function buildSingleColumn(g, groupRepeats, expandedRuns, parentColRunKey) {
  const { replyMap, unmatched } = matchRepliesToServerEvents(g.serverEvents, g.clientReplies);
  const serverEntries = [];

  if (!groupRepeats) {
    for (const ev of g.serverEvents) {
      serverEntries.push({
        isCollapsed: false,
        events: [ev],
        rep: ev,
        replies: replyMap.get(eventUid(ev)) || [],
        rpcOrigin: ev.callKind === 'rpc' ? ev : null,
        incomingCross: ev.callerEntity ? ev : null,
        replyMap,
      });
    }
  } else {
    // Group consecutive identical serverEvents within this sequence column
    let idx = 0;
    let runIdx = 0;
    while (idx < g.serverEvents.length) {
      const sig = repeatSignature(g.serverEvents[idx]);
      let end = idx + 1;
      while (end < g.serverEvents.length && repeatSignature(g.serverEvents[end]) === sig) end++;
      const runEvents = g.serverEvents.slice(idx, end);
      const runKey = `run:${g.seq}:${runEvents[0].subOrder}:${sig}:${runIdx++}`;

      if (runEvents.length === 1) {
        const ev = runEvents[0];
        serverEntries.push({
          isCollapsed: false,
          events: runEvents,
          rep: ev,
          replies: replyMap.get(eventUid(ev)) || [],
          rpcOrigin: ev.callKind === 'rpc' ? ev : null,
          incomingCross: ev.callerEntity ? ev : null,
          replyMap,
        });
      } else if (expandedRuns.has(runKey) || (parentColRunKey && expandedRuns.has(parentColRunKey))) {
        serverEntries.push({
          isCollapsed: false,
          expandedRunKey: parentColRunKey ? null : runKey,
          collapseKeys: parentColRunKey ? [parentColRunKey, runKey] : [runKey],
          events: runEvents,
          rep: runEvents[0],
          replies: runEvents.flatMap(e => replyMap.get(eventUid(e)) || []),
          rpcOrigin: runEvents[0].callKind === 'rpc' ? runEvents[0] : null,
          incomingCross: runEvents[0].callerEntity ? runEvents[0] : null,
          replyMap,
        });
      } else {
        serverEntries.push({
          isCollapsed: true,
          expandKeys: [runKey],
          events: runEvents,
          rep: runEvents[0],
          replies: runEvents.flatMap(e => replyMap.get(eventUid(e)) || []),
          rpcOrigin: runEvents[0].callKind === 'rpc' ? runEvents[0] : null,
          incomingCross: runEvents[0].callerEntity ? runEvents[0] : null,
          replyMap,
        });
      }
      idx = end;
    }
  }

  return {
    seqLabel: `#${g.seq}`,
    rawIndices: [g.index],
    hasState: g.hasState,
    serverEntries,
    broadcastEvents: g.broadcastEvents,
    clientSubEvents: g.clientSubEvents,
    crossEvents: g.crossEvents,
    unmatchedReplies: unmatched,
  };
}

function collapseSimpleEvents(events, enabled, keyFn) {
  if (!enabled || events.length <= 1) {
    return events.map(ev => ({ rep: ev, events: [ev] }));
  }
  const out = [];
  for (const ev of events) {
    const key = keyFn(ev);
    const prev = out[out.length - 1];
    if (prev && prev._key === key) prev.events.push(ev);
    else out.push({ _key: key, rep: ev, events: [ev] });
  }
  return out;
}

function avgDuration(events) {
  const nums = events.map(e => e.durationMs).filter(v => v != null && !Number.isNaN(v));
  if (nums.length === 0) return null;
  return nums.reduce((a, b) => a + b, 0) / nums.length;
}

function collapsedSubtitle(events, zoom) {
  const ev = events[0];
  const parts = [];
  if (zoom === 'detailed' && ev.service) parts.push(ev.service);
  const avg = avgDuration(events);
  if (avg != null) parts.push(`${formatMs(avg)} avg`);
  return parts.join(' · ');
}

function classifyServerVariant(ev) {
  if (ev.result && ev.result !== 'success') return 'error';
  if (ev.callKind === 'server_service') return 'server-service';
  if (ev.callKind === 'trigger' || ev.callKind === 'nested') return 'trigger';
  if (ev.callKind === 'init') return 'init';
  if (ev.callKind === 'query') return 'query';
  return 'server';
}

function serverPillTitle(ev) {
  if (ev.callKind === 'init') return `[MetaInit] v${ev.fromVersion ?? 0}→v${ev.toVersion ?? 0}`;
  const prefix = ev.callKind === 'server_service'
    ? '⚙ '
    : ev.callKind === 'trigger' ? '⚡ ' : ev.callKind === 'query' ? '? ' : ev.callKind === 'signal' ? '◉ ' : '';
  return prefix + (ev.method || ev.kind);
}

function serverPillSubtitle(ev, zoom) {
  const parts = [];
  if (zoom === 'detailed' && ev.service) parts.push(ev.service);
  if (ev.durationMs != null) parts.push(formatMs(ev.durationMs));
  if (ev.result && ev.result !== 'success') parts.push(`✗ ${ev.result}`);
  return parts.join(' · ');
}

function clientCallTitle(ev) {
  return `${ev.method || 'RPC'} (client)`;
}

function clientOutTitle(ev) {
  if (ev.kind === 'broadcast_sent') {
    const n = ev.subscriberCount ?? (ev.targetPlayers ? ev.targetPlayers.length : 1);
    return `📡 Broadcast ×${n}`;
  }
  if (ev.result && ev.result !== 'success') return `✗ ${ev.result}`;
  return `✓ Verified & Synced`;
}

function clientOutSubtitle(ev) {
  if (ev.kind === 'broadcast_sent') return ev.method || 'subscribers';
  const who = ev.callerId ? `player:${ev.callerId}` : '';
  const dur = ev.durationMs != null ? formatMs(ev.durationMs) : '';
  return [who, dur].filter(Boolean).join(' · ');
}

function formatSubKind(kind) {
  if (kind === 'subscribed') return '+ Subscribed';
  if (kind === 'reclaimed') return '↻ Reclaimed';
  if (kind === 'unsubscribed') return '− Unsubscribed';
  return kind;
}

function buildSignaturePreview(ev) {
  if (ev.callKind === 'init') {
    return `[MetaInit] Migration v${ev.fromVersion ?? 0} → v${ev.toVersion ?? 0}`;
  }
  const name = ev.method || ev.kind;
  if (ev.args && typeof ev.args === 'object' && !Array.isArray(ev.args)) {
    const entries = Object.entries(ev.args).map(([k, v]) => {
      const val = typeof v === 'string' ? JSON.stringify(v) : JSON.stringify(v);
      const shortVal = val && val.length > 26 ? val.slice(0, 23) + '…' : val;
      return `${k}: ${shortVal}`;
    });
    return `${name}(${entries.join(', ')})`;
  }
  return `${name}()`;
}
