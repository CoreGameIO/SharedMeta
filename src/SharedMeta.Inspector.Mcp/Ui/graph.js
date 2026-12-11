import { escapeHtml, shortType, splitEntityKey } from './json-view.js';

/**
 * Interactive SVG Dependency Graph renderer for `entity_graph`.
 *
 * Design goals:
 * - Full, readable method names on edges (without repetitive IService. prefixes),
 *   seated directly on the Bezier curve midpoint B(0.5) in the edge's own color.
 * - Clean 2-line nodes (state/role kicker + readable entity/player id) with exact
 *   ray-box edge endpoints so arrows always touch node borders at any angle.
 * - Clickable edges AND nodes with full method breakdown in the right detail card,
 *   plus rich hover tooltips, legend, node dragging, background pan, and wheel zoom.
 */
export class GraphView {
  constructor({ canvasEl, detailEl, callbacks }) {
    this.canvasEl = canvasEl;
    this.detailEl = detailEl;
    this.callbacks = callbacks;

    this.data = null;
    this.positions = new Map();
    this.nodeDims = new Map();
    this.selectedNode = null;
    this.selectedEdgeKey = null;
    this.hoveredEdgeKey = null;
    this.view = { x: 0, y: 0, scale: 1 };

    this._drag = null;
    this._pan = null;
    this._tooltipEl = null;
  }

  setData(graphData) {
    this.data = graphData;
    this.selectedNode = graphData?.center || null;
    this.selectedEdgeKey = null;
    this.hoveredEdgeKey = null;
    this._computeInitialLayout();
    this._fitToView();
    this.render();
  }

  _measureNodes() {
    this.nodeDims.clear();
    if (!this.data?.nodes) return;
    for (const node of this.data.nodes) {
      const { kicker, title } = formatNodeParts(node, node === this.data.center);
      const w = Math.max(168, Math.min(286, Math.max(title.length * 7.8, kicker.length * 6.5) + 38));
      const h = 52;
      this.nodeDims.set(node, { w, h, kicker, title });
    }
  }

  _computeInitialLayout() {
    this.positions.clear();
    this._measureNodes();
    if (!this.data || !Array.isArray(this.data.nodes) || this.data.nodes.length === 0) return;

    const center = this.data.center;
    const edges = this.data.edges || [];
    const players = [];
    const entities = [];
    for (const n of this.data.nodes) {
      if (n === center) continue;
      if (n.startsWith('player:')) players.push(n);
      else entities.push(n);
    }

    // Horizontal spacing wide enough for full method pills between columns
    const colGap = 420;
    const rowGap = 156;

    // Place center at origin (0, 0); players on the left, other entities on the right
    if (center) this.positions.set(center, { x: 0, y: 0 });

    // Order entities by number of connections to center (most connected near center Y)
    const countBetween = (a, b) => edges.reduce((sum, e) =>
      sum + ((e.from === a && e.to === b) || (e.from === b && e.to === a) ? (e.count || 1) : 0), 0);

    entities.sort((a, b) => countBetween(center, b) - countBetween(center, a) || a.localeCompare(b));
    entities.forEach((e, i) => {
      const y = (i - (entities.length - 1) / 2) * rowGap;
      this.positions.set(e, { x: colGap, y });
    });

    // Order players by average Y of the entities they connect to (barycenter reduces crossings!)
    const playerTargetY = (p) => {
      let sum = 0;
      let wt = 0;
      for (const e of edges) {
        const other = e.from === p ? e.to : e.to === p ? e.from : null;
        if (!other || !this.positions.has(other)) continue;
        const w = e.count || 1;
        sum += this.positions.get(other).y * w;
        wt += w;
      }
      return wt > 0 ? sum / wt : 0;
    };

    players.sort((a, b) => playerTargetY(a) - playerTargetY(b) || a.localeCompare(b));
    players.forEach((p, i) => {
      const y = (i - (players.length - 1) / 2) * rowGap;
      this.positions.set(p, { x: -colGap, y });
    });

    // Slight vertical stagger when there is a single entity + multiple players (or vice versa)
    // so horizontal edges from players to right-column entities don't pass straight through center
    if (center && players.length > 0 && entities.length > 0) {
      const hasSkipEdge = edges.some(e =>
        (players.includes(e.from) && entities.includes(e.to))
        || (entities.includes(e.from) && players.includes(e.to)));
      if (hasSkipEdge && entities.length === 1) {
        this.positions.set(center, { x: 0, y: 90 });
        this.positions.set(entities[0], { x: colGap, y: -90 });
        players.forEach((p, i) => {
          const targetY = playerTargetY(p);
          const slotY = players.length === 1 ? 0 : (i === 0 ? -90 : 90 + (i - 1) * rowGap);
          this.positions.set(p, { x: -colGap, y: Number.isFinite(targetY) && players.length <= 2 ? (targetY < 0 ? -90 : 90) : slotY });
        });
        // Prevent two players colliding on the same Y
        const usedY = new Set();
        for (const p of players) {
          const pos = this.positions.get(p);
          while (usedY.has(pos.y)) pos.y += rowGap;
          usedY.add(pos.y);
        }
      }
    }
  }

  _fitToView() {
    if (!this.data?.nodes?.length) {
      this.view = { x: 0, y: 0, scale: 1 };
      return;
    }
    const cw = Math.max(640, this.canvasEl.clientWidth || 860);
    const ch = Math.max(420, this.canvasEl.clientHeight || 520);

    let minX = Infinity, maxX = -Infinity, minY = Infinity, maxY = -Infinity;
    for (const node of this.data.nodes) {
      const p = this.positions.get(node);
      const d = this.nodeDims.get(node) || { w: 200, h: 52 };
      if (!p) continue;
      minX = Math.min(minX, p.x - d.w / 2);
      maxX = Math.max(maxX, p.x + d.w / 2);
      minY = Math.min(minY, p.y - d.h / 2 - 48);
      maxY = Math.max(maxY, p.y + d.h / 2 + 48);
    }
    if (!Number.isFinite(minX)) return;

    const padX = 72;
    const padY = 64;
    const bw = Math.max(240, maxX - minX + padX * 2);
    const bh = Math.max(200, maxY - minY + padY * 2);
    const scale = Math.min(1.15, Math.max(0.45, Math.min(cw / bw, ch / bh)));
    const midX = (minX + maxX) / 2;
    const midY = (minY + maxY) / 2;
    this.view = {
      scale,
      x: cw / 2 - midX * scale,
      y: ch / 2 - midY * scale,
    };
  }

  _zoomBy(factor, anchorClientX = null, anchorClientY = null) {
    const rect = this.canvasEl.getBoundingClientRect();
    const ax = anchorClientX !== null ? anchorClientX - rect.left : rect.width / 2;
    const ay = anchorClientY !== null ? anchorClientY - rect.top : rect.height / 2;
    const prevScale = this.view.scale;
    const nextScale = Math.min(2.2, Math.max(0.35, prevScale * factor));
    const worldX = (ax - this.view.x) / prevScale;
    const worldY = (ay - this.view.y) / prevScale;
    this.view = {
      scale: nextScale,
      x: ax - worldX * nextScale,
      y: ay - worldY * nextScale,
    };
    this.render();
  }

  render() {
    const el = this.canvasEl;
    if (!this.data || !this.data.nodes || this.data.nodes.length === 0) {
      el.innerHTML = `
        <div class="tl-empty">
          <h3>No dependency graph loaded</h3>
          <p>Choose an entity above to map all players, cross-entity calls, and broadcasts within <code>depth</code> hops.</p>
        </div>
      `;
      this._renderDetail();
      return;
    }

    const width = Math.max(640, el.clientWidth || 860);
    const height = Math.max(420, el.clientHeight || 520);
    const edges = this.data.edges || [];
    const pairSet = new Set(edges.map(e => edgeKey(e)));

    const defs = `
      <defs>
        <marker id="arr-cyan" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="7.5" markerHeight="7.5" orient="auto-start-reverse">
          <path d="M 0 1 L 10 5 L 0 9 z" fill="#5bc0eb" />
        </marker>
        <marker id="arr-amber" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="7.5" markerHeight="7.5" orient="auto-start-reverse">
          <path d="M 0 1 L 10 5 L 0 9 z" fill="#f5b82e" />
        </marker>
        <marker id="arr-green" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="7.5" markerHeight="7.5" orient="auto-start-reverse">
          <path d="M 0 1 L 10 5 L 0 9 z" fill="#34d399" />
        </marker>
        <marker id="arr-red" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="7.5" markerHeight="7.5" orient="auto-start-reverse">
          <path d="M 0 1 L 10 5 L 0 9 z" fill="#f87171" />
        </marker>
        <filter id="g-glow" x="-20%" y="-20%" width="140%" height="140%">
          <feDropShadow dx="0" dy="0" stdDeviation="3" flood-color="#ffffff" flood-opacity="0.35" />
        </filter>
      </defs>
    `;

    // Determine active highlight state
    const activeEdge = this.selectedEdgeKey
      ? edges.find(e => edgeKey(e) === this.selectedEdgeKey) || null
      : null;

    const edgesSvg = edges.map(edge => {
      const p1 = this.positions.get(edge.from);
      const p2 = this.positions.get(edge.to);
      if (!p1 || !p2) return '';

      const d1 = this.nodeDims.get(edge.from) || { w: 180, h: 52 };
      const d2 = this.nodeDims.get(edge.to) || { w: 180, h: 52 };

      const key = edgeKey(edge);
      const meta = classifyEdge(edge);
      const hasReverse = pairSet.has(edgeKey({ from: edge.to, to: edge.from }));
      const geom = computeEdgeGeometry(p1, p2, d1, d2, hasReverse);
      const { sx, sy, cx, cy, ex, ey, lx, ly } = geom;

      const labelText = formatEdgePillLabel(edge, meta);
      const pillW = Math.max(86, Math.min(340, labelText.length * 6.8 + 28));
      const pillH = 24;

      const isEdgeSelected = key === this.selectedEdgeKey;
      const isEdgeHovered = key === this.hoveredEdgeKey;
      const isHighlighted = isEdgeSelected || isEdgeHovered
        || (!this.selectedEdgeKey && (!this.selectedNode || edge.from === this.selectedNode || edge.to === this.selectedNode));

      const opacity = isEdgeSelected || isEdgeHovered ? '1' : isHighlighted ? '0.94' : '0.42';
      const strokeW = isEdgeSelected ? 3.2 : isEdgeHovered ? 2.8 : isHighlighted ? 2.2 : 1.6;
      const pillStroke = isEdgeSelected ? '#ffffff' : meta.color;
      const pillStrokeW = isEdgeSelected ? 2 : isEdgeHovered ? 1.6 : 1.15;
      const pillBg = isEdgeSelected ? '#153852' : '#0b1e2e';

      return `
        <g class="g-edge ${isEdgeSelected ? 'is-selected' : ''}" data-edge="${escapeHtml(key)}" opacity="${opacity}">
          <path d="M ${sx} ${sy} Q ${cx} ${cy} ${ex} ${ey}"
                fill="none" stroke="transparent" stroke-width="18" class="g-edge-hit" />
          <path d="M ${sx} ${sy} Q ${cx} ${cy} ${ex} ${ey}"
                fill="none" stroke="${meta.color}" stroke-width="${strokeW}" ${meta.dash} class="g-edge-line"
                marker-end="${meta.marker}" ${isEdgeSelected ? 'filter="url(#g-glow)"' : ''} />
          <g class="g-edge-label" transform="translate(${lx}, ${ly})">
            <rect x="${-pillW / 2}" y="${-pillH / 2}" width="${pillW}" height="${pillH}" rx="12"
                  fill="${pillBg}" stroke="${pillStroke}" stroke-opacity="${isEdgeSelected ? '1' : '0.82'}" stroke-width="${pillStrokeW}" />
            <circle cx="${-pillW / 2 + 10}" cy="0" r="3.2" fill="${meta.color}" />
            <text x="5" y="3.8" text-anchor="middle" fill="#ecf6fd" font-size="10.8" font-weight="600" font-family="var(--font-mono)">
              ${escapeHtml(labelText)}
            </text>
          </g>
        </g>
      `;
    }).join('');

    const nodesSvg = this.data.nodes.map(node => {
      const pos = this.positions.get(node) || { x: 0, y: 0 };
      const dim = this.nodeDims.get(node) || { w: 180, h: 52, kicker: 'ENTITY', title: shortType(node) };
      const isPlayer = node.startsWith('player:');
      const isCenter = node === this.data.center;
      const isSelected = node === this.selectedNode;
      const isEdgeEndpoint = activeEdge && (activeEdge.from === node || activeEdge.to === node);
      const isDimmed = (activeEdge && !isEdgeEndpoint)
        || (!activeEdge && this.selectedNode && !isSelected && !edges.some(e =>
          (e.from === this.selectedNode && e.to === node) || (e.to === this.selectedNode && e.from === node)));

      const fill = isPlayer ? '#1a4969' : isCenter ? '#235172' : '#14364f';
      const stroke = isSelected || isEdgeEndpoint
        ? '#ffffff'
        : isCenter ? '#f5b82e' : isPlayer ? '#5bc0eb' : '#4a83a8';
      const strokeW = isSelected || isEdgeEndpoint ? 2.6 : isCenter ? 2.4 : 1.6;
      const rx = isPlayer ? 26 : 12;
      const kickerColor = isPlayer ? '#8ecae6' : isCenter ? '#ffd166' : '#f5b82e';

      return `
        <g class="g-node ${isCenter ? 'is-center' : ''} ${isSelected ? 'is-selected' : ''}"
           data-node="${escapeHtml(node)}" transform="translate(${pos.x}, ${pos.y})"
           opacity="${isDimmed ? '0.45' : '1'}">
          ${isCenter ? `<rect x="${-dim.w / 2 - 5}" y="${-dim.h / 2 - 5}" width="${dim.w + 10}" height="${dim.h + 10}" rx="${rx + 4}" fill="none" stroke="#f5b82e" stroke-opacity="0.28" stroke-width="4" />` : ''}
          <rect x="${-dim.w / 2}" y="${-dim.h / 2}" width="${dim.w}" height="${dim.h}" rx="${rx}"
                fill="${fill}" stroke="${stroke}" stroke-width="${strokeW}" />
          <text text-anchor="middle" y="-9" fill="${kickerColor}" font-size="9.2" font-weight="700" letter-spacing="0.06em" font-family="var(--font-sans)">
            ${escapeHtml(dim.kicker)}
          </text>
          <text text-anchor="middle" y="10" fill="#f8fafc" font-size="12" font-weight="600" font-family="var(--font-mono)">
            ${escapeHtml(dim.title)}
          </text>
        </g>
      `;
    }).join('');

    const zoomPct = Math.round(this.view.scale * 100);

    el.innerHTML = `
      <svg class="graph-svg" width="${width}" height="${height}" viewBox="0 0 ${width} ${height}">
        ${defs}
        <g class="g-viewport" transform="translate(${this.view.x}, ${this.view.y}) scale(${this.view.scale})">
          ${edgesSvg}
          ${nodesSvg}
        </g>
      </svg>
      <div class="graph-controls">
        <button type="button" class="btn btn-xs" id="g-zoom-out" title="Zoom out">−</button>
        <span class="graph-zoom-pct">${zoomPct}%</span>
        <button type="button" class="btn btn-xs" id="g-zoom-in" title="Zoom in">+</button>
        <button type="button" class="btn btn-xs" id="g-zoom-fit" title="Fit graph to view">Fit</button>
      </div>
      <div class="graph-legend">
        <span class="g-leg-item"><span class="g-leg-line g-leg-cyan"></span>Client RPC / Signal</span>
        <span class="g-leg-item"><span class="g-leg-line g-leg-green"></span>Broadcast</span>
        <span class="g-leg-item"><span class="g-leg-line g-leg-amber"></span>Cross-Entity / Query</span>
        <span class="g-leg-sep">·</span>
        <span class="g-leg-hint">Click edge or node · Drag nodes · Scroll to zoom</span>
      </div>
      <div class="graph-tooltip" id="g-tooltip" hidden></div>
    `;

    this._tooltipEl = el.querySelector('#g-tooltip');
    this._wireInteractions(el, edges);
    this._renderDetail();
  }

  _wireInteractions(el, edges) {
    const svg = el.querySelector('.graph-svg');
    if (!svg) return;

    el.querySelector('#g-zoom-in')?.addEventListener('click', () => this._zoomBy(1.2));
    el.querySelector('#g-zoom-out')?.addEventListener('click', () => this._zoomBy(1 / 1.2));
    el.querySelector('#g-zoom-fit')?.addEventListener('click', () => {
      this._fitToView();
      this.render();
    });

    // Mouse wheel zoom around cursor
    svg.addEventListener('wheel', (e) => {
      e.preventDefault();
      const factor = e.deltaY < 0 ? 1.12 : 1 / 1.12;
      this._zoomBy(factor, e.clientX, e.clientY);
    }, { passive: false });

    // Edge click & hover tooltip
    const edgeByKey = new Map(edges.map(e => [edgeKey(e), e]));
    svg.querySelectorAll('.g-edge').forEach(g => {
      const key = g.getAttribute('data-edge');
      const edge = edgeByKey.get(key);
      g.addEventListener('click', (e) => {
        e.stopPropagation();
        this.selectedEdgeKey = key;
        this.selectedNode = null;
        this.render();
      });
      g.addEventListener('mouseenter', (e) => {
        if (!edge || this._drag || this._pan) return;
        this._showEdgeTooltip(edge, e);
      });
      g.addEventListener('mousemove', (e) => {
        if (!edge || this._drag || this._pan) return;
        this._positionTooltip(e);
      });
      g.addEventListener('mouseleave', () => this._hideTooltip());
    });

    // Node drag, click & hover tooltip (window-bound listeners + in-place SVG updates for 60fps drag)
    const pairSet = new Set(edges.map(e => edgeKey(e)));
    const edgeElMap = new Map();
    svg.querySelectorAll('.g-edge').forEach(g => edgeElMap.set(g.getAttribute('data-edge'), g));
    const nodeElMap = new Map();
    svg.querySelectorAll('.g-node').forEach(g => nodeElMap.set(g.getAttribute('data-node'), g));

    const updateDraggedNodeDom = (draggedNode) => {
      const pos = this.positions.get(draggedNode);
      const nodeEl = nodeElMap.get(draggedNode);
      if (pos && nodeEl) nodeEl.setAttribute('transform', `translate(${pos.x}, ${pos.y})`);
      for (const edge of edges) {
        if (edge.from !== draggedNode && edge.to !== draggedNode) continue;
        const p1 = this.positions.get(edge.from);
        const p2 = this.positions.get(edge.to);
        const edgeEl = edgeElMap.get(edgeKey(edge));
        if (!p1 || !p2 || !edgeEl) continue;
        const d1 = this.nodeDims.get(edge.from) || { w: 180, h: 52 };
        const d2 = this.nodeDims.get(edge.to) || { w: 180, h: 52 };
        const hasReverse = pairSet.has(edgeKey({ from: edge.to, to: edge.from }));
        const { sx, sy, cx, cy, ex, ey, lx, ly } = computeEdgeGeometry(p1, p2, d1, d2, hasReverse);
        const pathD = `M ${sx} ${sy} Q ${cx} ${cy} ${ex} ${ey}`;
        edgeEl.querySelector('.g-edge-hit')?.setAttribute('d', pathD);
        edgeEl.querySelector('.g-edge-line')?.setAttribute('d', pathD);
        edgeEl.querySelector('.g-edge-label')?.setAttribute('transform', `translate(${lx}, ${ly})`);
      }
    };

    const onWindowMouseMove = (e) => {
      if (this._drag) {
        const dx = (e.clientX - this._drag.startX) / this.view.scale;
        const dy = (e.clientY - this._drag.startY) / this.view.scale;
        if (Math.abs(e.clientX - this._drag.startX) > 3 || Math.abs(e.clientY - this._drag.startY) > 3) {
          this._drag.moved = true;
        }
        this.positions.set(this._drag.node, {
          x: this._drag.origX + dx,
          y: this._drag.origY + dy,
        });
        updateDraggedNodeDom(this._drag.node);
      } else if (this._pan) {
        const dx = e.clientX - this._pan.startX;
        const dy = e.clientY - this._pan.startY;
        if (Math.abs(dx) > 3 || Math.abs(dy) > 3) this._pan.moved = true;
        this.view.x = this._pan.origX + dx;
        this.view.y = this._pan.origY + dy;
        const vp = svg.querySelector('.g-viewport');
        if (vp) vp.setAttribute('transform', `translate(${this.view.x}, ${this.view.y}) scale(${this.view.scale})`);
      }
    };

    const onWindowMouseUp = () => {
      window.removeEventListener('mousemove', onWindowMouseMove);
      window.removeEventListener('mouseup', onWindowMouseUp);
      if (this._drag) {
        const { node, moved } = this._drag;
        this._drag = null;
        if (!moved) {
          this.selectedNode = node;
          this.selectedEdgeKey = null;
          this.render();
        }
      }
      if (this._pan) {
        const wasMoved = this._pan.moved;
        this._pan = null;
        if (!wasMoved && (this.selectedEdgeKey || this.selectedNode !== this.data?.center)) {
          this.selectedEdgeKey = null;
          this.selectedNode = this.data?.center || null;
          this.render();
        }
      }
    };

    svg.querySelectorAll('.g-node').forEach(g => {
      const node = g.getAttribute('data-node');
      g.addEventListener('mousedown', (e) => {
        if (e.button !== 0) return;
        this._hideTooltip();
        const pos = this.positions.get(node) || { x: 0, y: 0 };
        this._drag = {
          node,
          startX: e.clientX,
          startY: e.clientY,
          origX: pos.x,
          origY: pos.y,
          moved: false,
        };
        window.addEventListener('mousemove', onWindowMouseMove);
        window.addEventListener('mouseup', onWindowMouseUp);
        e.stopPropagation();
      });
      g.addEventListener('mouseenter', (e) => {
        if (this._drag || this._pan) return;
        this._showNodeTooltip(node, e);
      });
      g.addEventListener('mousemove', (e) => {
        if (this._drag || this._pan) return;
        this._positionTooltip(e);
      });
      g.addEventListener('mouseleave', () => this._hideTooltip());
    });

    // Background drag to pan
    svg.addEventListener('mousedown', (e) => {
      if (e.button !== 0) return;
      if (e.target.closest('.g-node') || e.target.closest('.g-edge')) return;
      this._hideTooltip();
      this._pan = {
        startX: e.clientX,
        startY: e.clientY,
        origX: this.view.x,
        origY: this.view.y,
        moved: false,
      };
      window.addEventListener('mousemove', onWindowMouseMove);
      window.addEventListener('mouseup', onWindowMouseUp);
    });

    svg.addEventListener('mouseleave', () => this._hideTooltip());
  }

  _showEdgeTooltip(edge, mouseEvent) {
    const tip = this._tooltipEl;
    if (!tip) return;
    const meta = classifyEdge(edge);
    const entries = getEdgeMethodEntries(edge);
    const maxRows = 8;
    const shown = entries.slice(0, maxRows);
    const more = entries.length - shown.length;

    tip.innerHTML = `
      <div class="gt-head">
        <span class="gt-dot" style="background:${meta.color}"></span>
        <span class="gt-kind">${escapeHtml(meta.kindLabel)}</span>
        <span class="gt-total">×${edge.count ?? 0}${edge.errors ? ` · ${edge.errors} err` : ''}</span>
      </div>
      <div class="gt-route">
        <span>${escapeHtml(shortType(edge.from))}</span>
        <span class="gt-arrow">→</span>
        <span>${escapeHtml(shortType(edge.to))}</span>
      </div>
      <div class="gt-methods">
        ${shown.map(([m, c]) => `
          <div class="gt-method-row">
            <code>${escapeHtml(m.replace(/^broadcast /, ''))}</code>
            ${c != null ? `<span class="gt-cnt">×${c}</span>` : ''}
          </div>
        `).join('')}
        ${more > 0 ? `<div class="gt-more">+${more} more (click edge to view all)</div>` : ''}
      </div>
    `;
    tip.hidden = false;
    this._positionTooltip(mouseEvent);
  }

  _showNodeTooltip(node, mouseEvent) {
    const tip = this._tooltipEl;
    if (!tip) return;
    const isPlayer = node.startsWith('player:');
    const edges = this.data?.edges || [];
    const inc = edges.filter(e => e.to === node).length;
    const out = edges.filter(e => e.from === node).length;
    tip.innerHTML = `
      <div class="gt-head">
        <span class="gt-kind">${isPlayer ? 'PLAYER' : node === this.data?.center ? 'FOCAL ENTITY' : 'ENTITY'}</span>
        <span class="gt-total">${inc} in · ${out} out</span>
      </div>
      <div class="gt-full-id"><code>${escapeHtml(node)}</code></div>
    `;
    tip.hidden = false;
    this._positionTooltip(mouseEvent);
  }

  _positionTooltip(mouseEvent) {
    const tip = this._tooltipEl;
    if (!tip || tip.hidden) return;
    const rect = this.canvasEl.getBoundingClientRect();
    let x = mouseEvent.clientX - rect.left + 14;
    let y = mouseEvent.clientY - rect.top + 14;
    const tw = tip.offsetWidth || 260;
    const th = tip.offsetHeight || 100;
    if (x + tw > rect.width - 10) x = Math.max(10, mouseEvent.clientX - rect.left - tw - 14);
    if (y + th > rect.height - 10) y = Math.max(10, mouseEvent.clientY - rect.top - th - 14);
    tip.style.left = `${x}px`;
    tip.style.top = `${y}px`;
  }

  _hideTooltip() {
    if (this._tooltipEl) this._tooltipEl.hidden = true;
  }

  _renderDetail() {
    const el = this.detailEl;
    if (!el) return;
    if (!this.data) {
      el.innerHTML = `<div class="muted-note">Load a graph to inspect nodes and edges.</div>`;
      return;
    }

    if (this.selectedEdgeKey) {
      const edge = (this.data.edges || []).find(e => edgeKey(e) === this.selectedEdgeKey);
      if (edge) {
        this._renderEdgeDetail(edge);
        return;
      }
    }

    if (!this.selectedNode) {
      el.innerHTML = `<div class="muted-note">Click any node or edge in the graph to inspect its connections.</div>`;
      return;
    }

    const node = this.selectedNode;
    const isPlayer = node.startsWith('player:');
    const playerId = isPlayer ? node.slice(7) : '';
    const { stateType, entityId } = isPlayer ? { stateType: '', entityId: '' } : splitEntityKey(node);
    const incoming = (this.data.edges || []).filter(e => e.to === node);
    const outgoing = (this.data.edges || []).filter(e => e.from === node);

    const renderEdgeRow = (e, dir) => {
      const meta = classifyEdge(e);
      const other = dir === 'in' ? e.from : e.to;
      const entries = getEdgeMethodEntries(e);
      return `
        <button type="button" class="edge-list-row edge-list-btn" data-select-edge="${escapeHtml(edgeKey(e))}">
          <div class="edge-row-top">
            <span class="edge-row-peer">
              <span class="gt-dot" style="background:${meta.color}"></span>
              <strong>${dir === 'out' ? '→ ' : ''}${escapeHtml(shortType(other))}</strong>
            </span>
            <span class="badge ${e.errors ? 'badge-error' : 'badge-neutral'}">×${e.count}</span>
          </div>
          <div class="edge-row-kind">${escapeHtml(meta.kindLabel)}</div>
          <div class="edge-methods-list">
            ${entries.map(([m, c]) => `
              <div class="edge-method-line">
                <span>${escapeHtml(m.replace(/^broadcast /, ''))}</span>
                ${c != null ? `<span class="edge-method-cnt">×${c}</span>` : ''}
              </div>
            `).join('')}
          </div>
        </button>
      `;
    };

    el.innerHTML = `
      <div class="shared-card">
        <div class="shared-card-header">
          <div class="shared-card-header-top">
            <span class="shared-card-kicker">${isPlayer ? 'PLAYER NODE' : node === this.data.center ? 'FOCAL ENTITY' : 'ENTITY NODE'}</span>
            <span class="shared-card-seq">${this.data.eventsScanned ?? 0} scanned</span>
          </div>
          <div class="shared-card-title" title="${escapeHtml(node)}">${escapeHtml(shortType(node))}</div>
        </div>
        <div class="shared-card-body">
          <div class="card-actions">
            ${!isPlayer ? `
              <button type="button" class="btn btn-xs btn-amber" id="g-open-tl">Timeline</button>
              <button type="button" class="btn btn-xs btn-cyan" id="g-recenter">Re-center</button>
              <button type="button" class="btn btn-xs" id="g-watch">Watch Full</button>
              <button type="button" class="btn btn-xs" id="g-live-state">Live State</button>
            ` : `
              <button type="button" class="btn btn-xs btn-cyan" id="g-watch-player">Watch Player</button>
              <button type="button" class="btn btn-xs" id="g-filter-player">Filter Calls</button>
            `}
          </div>
          <div class="kv-section">
            <div class="kv-title">Incoming (${incoming.length})</div>
            ${incoming.length === 0 ? '<div class="muted-note">None in window</div>' : incoming.map(e => renderEdgeRow(e, 'in')).join('')}
          </div>
          <div class="kv-section">
            <div class="kv-title">Outgoing (${outgoing.length})</div>
            ${outgoing.length === 0 ? '<div class="muted-note">None in window</div>' : outgoing.map(e => renderEdgeRow(e, 'out')).join('')}
          </div>
        </div>
      </div>
    `;

    el.querySelector('#g-open-tl')?.addEventListener('click', () => this.callbacks.onOpenTimeline(stateType, entityId));
    el.querySelector('#g-recenter')?.addEventListener('click', () => this.callbacks.onRecenter(stateType, entityId));
    el.querySelector('#g-watch')?.addEventListener('click', () => this.callbacks.onWatchEntity(entityId));
    el.querySelector('#g-live-state')?.addEventListener('click', () => this.callbacks.onOpenLiveState(stateType, entityId));
    el.querySelector('#g-watch-player')?.addEventListener('click', () => this.callbacks.onWatchPlayer(playerId));
    el.querySelector('#g-filter-player')?.addEventListener('click', () => this.callbacks.onFilterPlayer(playerId));
    el.querySelectorAll('[data-select-edge]').forEach(btn => {
      btn.addEventListener('click', () => {
        this.selectedEdgeKey = btn.getAttribute('data-select-edge');
        this.selectedNode = null;
        this.render();
      });
    });
  }

  _renderEdgeDetail(edge) {
    const el = this.detailEl;
    const meta = classifyEdge(edge);
    const entries = getEdgeMethodEntries(edge);
    const fromIsPlayer = edge.from.startsWith('player:');
    const toIsPlayer = edge.to.startsWith('player:');
    const fromParts = fromIsPlayer ? null : splitEntityKey(edge.from);
    const toParts = toIsPlayer ? null : splitEntityKey(edge.to);

    el.innerHTML = `
      <div class="shared-card">
        <div class="shared-card-header">
          <div class="shared-card-header-top">
            <span class="shared-card-kicker">EDGE · ${escapeHtml(meta.kindLabel.toUpperCase())}</span>
            <span class="shared-card-seq">×${edge.count ?? 0}${edge.errors ? ` · ${edge.errors} err` : ''}</span>
          </div>
          <div class="shared-card-title">${escapeHtml(shortType(edge.from))} → ${escapeHtml(shortType(edge.to))}</div>
        </div>
        <div class="shared-card-body">
          <div class="g-edge-endpoints">
            <button type="button" class="g-endpoint-btn" id="ge-pick-from" title="${escapeHtml(edge.from)}">
              <span class="g-endpoint-role">FROM</span>
              <code>${escapeHtml(shortType(edge.from))}</code>
            </button>
            <div class="g-endpoint-arrow" style="color:${meta.color}">↓ ${escapeHtml(meta.kindLabel)}</div>
            <button type="button" class="g-endpoint-btn" id="ge-pick-to" title="${escapeHtml(edge.to)}">
              <span class="g-endpoint-role">TO</span>
              <code>${escapeHtml(shortType(edge.to))}</code>
            </button>
          </div>
          <div class="card-actions">
            ${fromParts ? `<button type="button" class="btn btn-xs btn-amber" id="ge-from-tl">From Timeline</button>` : ''}
            ${toParts ? `<button type="button" class="btn btn-xs btn-amber" id="ge-to-tl">To Timeline</button>` : ''}
            ${fromIsPlayer ? `<button type="button" class="btn btn-xs btn-cyan" id="ge-from-player">Filter Player</button>` : ''}
            ${toIsPlayer ? `<button type="button" class="btn btn-xs btn-cyan" id="ge-to-player">Filter Player</button>` : ''}
          </div>
          <div class="kv-section">
            <div class="kv-title">Methods (${entries.length})</div>
            <div class="edge-methods-list">
              ${entries.map(([m, c]) => {
                const clean = m.replace(/^broadcast /, '');
                return `
                  <button type="button" class="edge-method-btn" data-filter-method="${escapeHtml(clean)}" title="Filter ${escapeHtml(clean)} in Live Stream">
                    <code>${escapeHtml(clean)}</code>
                    ${c != null ? `<span class="badge badge-neutral">×${c}</span>` : ''}
                  </button>
                `;
              }).join('')}
            </div>
          </div>
        </div>
      </div>
    `;

    el.querySelector('#ge-pick-from')?.addEventListener('click', () => {
      this.selectedNode = edge.from;
      this.selectedEdgeKey = null;
      this.render();
    });
    el.querySelector('#ge-pick-to')?.addEventListener('click', () => {
      this.selectedNode = edge.to;
      this.selectedEdgeKey = null;
      this.render();
    });
    el.querySelector('#ge-from-tl')?.addEventListener('click', () => this.callbacks.onOpenTimeline(fromParts.stateType, fromParts.entityId));
    el.querySelector('#ge-to-tl')?.addEventListener('click', () => this.callbacks.onOpenTimeline(toParts.stateType, toParts.entityId));
    el.querySelector('#ge-from-player')?.addEventListener('click', () => this.callbacks.onFilterPlayer(edge.from.slice(7)));
    el.querySelector('#ge-to-player')?.addEventListener('click', () => this.callbacks.onFilterPlayer(edge.to.slice(7)));
    el.querySelectorAll('[data-filter-method]').forEach(btn => {
      btn.addEventListener('click', () => {
        if (this.callbacks.onFilterMethod) {
          this.callbacks.onFilterMethod(btn.getAttribute('data-filter-method'));
        }
      });
    });
  }
}

// ── Helpers ──────────────────────────────────────────────────────────────────

function edgeKey(edge) {
  return JSON.stringify([edge.from, edge.to]);
}

function computeEdgeGeometry(p1, p2, d1, d2, hasReverse) {
  const dx = p2.x - p1.x;
  const dy = p2.y - p1.y;
  const dist = Math.hypot(dx, dy) || 1;
  const ux = dx / dist;
  const uy = dy / dist;

  const tStart = rayBoxDistance(d1.w / 2 + 4, d1.h / 2 + 4, ux, uy);
  const tEnd = rayBoxDistance(d2.w / 2 + 7, d2.h / 2 + 7, -ux, -uy);
  const trimS = Math.min(tStart, dist * 0.42);
  const trimE = Math.min(tEnd, dist * 0.42);

  const sx = p1.x + ux * trimS;
  const sy = p1.y + uy * trimS;
  const ex = p2.x - ux * trimE;
  const ey = p2.y - uy * trimE;

  const curveOffset = hasReverse ? Math.max(88, Math.min(130, dist * 0.24)) : 0;
  const cx = (sx + ex) / 2 - uy * curveOffset;
  const cy = (sy + ey) / 2 + ux * curveOffset;

  const lx = 0.25 * sx + 0.5 * cx + 0.25 * ex;
  const ly = 0.25 * sy + 0.5 * cy + 0.25 * ey;
  return { sx, sy, cx, cy, ex, ey, lx, ly };
}

function midEllipsis(text, maxLen) {
  if (!text || text.length <= maxLen) return text || '';
  const keepHead = Math.ceil((maxLen - 1) * 0.55);
  const keepTail = maxLen - 1 - keepHead;
  return `${text.slice(0, keepHead)}…${text.slice(text.length - keepTail)}`;
}

function formatNodeParts(node, isCenter) {
  if (node.startsWith('player:')) {
    const id = node.slice(7);
    return {
      kicker: 'PLAYER',
      title: midEllipsis(id, 28),
    };
  }
  const { stateType, entityId } = splitEntityKey(node);
  const shortSt = shortType(stateType).toUpperCase();
  return {
    kicker: isCenter ? `★ FOCAL · ${shortSt}` : shortSt,
    title: midEllipsis(entityId || shortType(node), 28),
  };
}

function classifyEdge(edge) {
  const kinds = Array.isArray(edge.kinds) ? edge.kinds : [];
  const methods = edge.methods || [];
  const isBroadcast = (kinds.length > 0 && kinds.every(k => k === 'broadcast'))
    || (kinds.length === 0 && methods.length > 0 && methods.every(m => m.startsWith('broadcast ')));
  const isFromPlayer = edge.from.startsWith('player:');
  const hasError = (edge.errors || 0) > 0;

  let kindLabel;
  if (isBroadcast) kindLabel = 'Broadcast';
  else if (isFromPlayer) {
    if (kinds.length === 1 && kinds[0] === 'signal') kindLabel = 'Signal';
    else if (kinds.length === 1 && kinds[0] === 'query') kindLabel = 'Client Query';
    else if (kinds.includes('rpc') && kinds.includes('signal')) kindLabel = 'Client RPC + Signal';
    else kindLabel = 'Client RPC';
  } else if (kinds.length === 1 && kinds[0] === 'query') kindLabel = 'Query';
  else if (kinds.length === 1 && kinds[0] === 'notification') kindLabel = 'Notification (OneWay)';
  else if (kinds.includes('query') && kinds.includes('cross_entity')) kindLabel = 'Cross-Entity + Query';
  else kindLabel = 'Cross-Entity';

  const color = hasError ? '#f87171' : isBroadcast ? '#34d399' : isFromPlayer ? '#5bc0eb' : '#f5b82e';
  const marker = hasError ? 'url(#arr-red)' : isBroadcast ? 'url(#arr-green)' : isFromPlayer ? 'url(#arr-cyan)' : 'url(#arr-amber)';
  const dash = isBroadcast ? 'stroke-dasharray="6 5"' : '';
  return { isBroadcast, isFromPlayer, hasError, kindLabel, color, marker, dash };
}

function stripServicePrefix(method) {
  const clean = (method || '').replace(/^broadcast /, '');
  const dot = clean.lastIndexOf('.');
  return dot >= 0 ? clean.slice(dot + 1) : clean;
}

function getEdgeMethodEntries(edge) {
  if (edge.methodCounts && typeof edge.methodCounts === 'object') {
    const entries = Object.entries(edge.methodCounts);
    if (entries.length > 0) return entries;
  }
  return (edge.methods || []).map(m => [m, null]);
}

function formatEdgePillLabel(edge, meta) {
  const entries = getEdgeMethodEntries(edge);
  const names = entries.map(([m]) => stripServicePrefix(m)).filter(Boolean);
  const prefix = meta.isBroadcast ? '📡 ' : '';
  const cnt = edge.count > 1 ? ` ×${edge.count}` : '';
  const err = edge.errors > 0 ? ` ✗${edge.errors}` : '';

  if (names.length === 0) return `${prefix}${meta.kindLabel}${cnt}${err}`;
  if (names.length === 1) {
    const m = names[0].length > 34 ? names[0].slice(0, 32) + '…' : names[0];
    return `${prefix}${m}${cnt}${err}`;
  }
  const first = names[0].length > 26 ? names[0].slice(0, 24) + '…' : names[0];
  return `${prefix}${first} +${names.length - 1}${cnt ? ' ·' + cnt : ''}${err}`;
}

/**
 * Distance from center of an axis-aligned box (halfW × halfH) along unit vector (ux, uy)
 * to its perimeter. Keeps arrowheads crisp at node borders at any angle.
 */
function rayBoxDistance(halfW, halfH, ux, uy) {
  const tx = Math.abs(ux) > 1e-6 ? halfW / Math.abs(ux) : Infinity;
  const ty = Math.abs(uy) > 1e-6 ? halfH / Math.abs(uy) : Infinity;
  return Math.min(tx, ty);
}
