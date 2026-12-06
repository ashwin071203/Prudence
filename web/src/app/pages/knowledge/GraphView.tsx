import { memo, useEffect, useMemo } from 'react'
import {
  Background, Controls, Handle, MarkerType, Position, ReactFlow, ReactFlowProvider, useReactFlow,
  type Edge, type Node, type NodeProps,
} from '@xyflow/react'
import '@xyflow/react/dist/style.css'
import type { GraphData, GraphEdge, GraphNode } from '../../../lib/types'
import { KindIcon, kindInfo, relationLabel } from './shared'

type EntityNodeData = { node: GraphNode; focus: boolean; selected: boolean }
type EntityFlowNode = Node<EntityNodeData, 'entity'>

const reducedMotion = () => typeof window !== 'undefined' && window.matchMedia?.('(prefers-reduced-motion: reduce)').matches

const EntityNode = memo(function EntityNode({ data }: NodeProps<EntityFlowNode>) {
  const { node, focus, selected } = data
  const cls = ['gnode', `gnode-${node.kind}`, focus && 'gnode-focus', selected && 'gnode-selected', (node.isStub || node.deleted || node.outdated) && 'gnode-muted'].filter(Boolean).join(' ')
  return (
    <div className={cls} title={`${kindInfo(node.kind).label}: ${node.title}${node.status ? ` (${node.status})` : ''}`}>
      <Handle type="target" position={Position.Top} className="gnode-handle" isConnectable={false} />
      <KindIcon kind={node.kind} size={13} />
      <span className="gnode-title">{node.title}</span>
      <Handle type="source" position={Position.Bottom} className="gnode-handle" isConnectable={false} />
    </div>
  )
})

const nodeTypes = { entity: EntityNode }

/**
 * Radial layout: the focus in the centre, its neighbours on a ring, second-degree neighbours on an outer ring next to
 * the neighbour that brought them in. Deterministic, so the same data always draws the same picture.
 */
function layout(data: GraphData): Map<string, { x: number; y: number }> {
  const pos = new Map<string, { x: number; y: number }>()
  if (!data.focus) return pos
  pos.set(data.focus, { x: 0, y: 0 })
  const ring1 = data.nodes.filter((n) => n.depth === 1).sort((a, b) => a.kind.localeCompare(b.kind) || a.title.localeCompare(b.title))
  const r1 = Math.max(240, (ring1.length * 150) / (2 * Math.PI))
  const angle = new Map<string, number>()
  ring1.forEach((n, i) => {
    const a = (2 * Math.PI * i) / Math.max(1, ring1.length) - Math.PI / 2
    angle.set(n.id, a)
    pos.set(n.id, { x: r1 * Math.cos(a), y: r1 * Math.sin(a) })
  })
  const ring2 = data.nodes.filter((n) => n.depth === 2)
  const parentOf = new Map<string, string>()
  for (const e of data.edges) {
    if (ring2.some((n) => n.id === e.to) && angle.has(e.from) && !parentOf.has(e.to)) parentOf.set(e.to, e.from)
    if (ring2.some((n) => n.id === e.from) && angle.has(e.to) && !parentOf.has(e.from)) parentOf.set(e.from, e.to)
  }
  const groups = new Map<string, GraphNode[]>()
  for (const n of ring2) {
    const p = parentOf.get(n.id) ?? ''
    groups.set(p, [...(groups.get(p) ?? []), n])
  }
  const r2 = r1 + 260
  const step = ring1.length > 0 ? (2 * Math.PI) / ring1.length : 2 * Math.PI
  for (const [parent, kids] of groups) {
    const base = angle.get(parent) ?? 0
    kids.forEach((n, i) => {
      const spread = Math.min(step * 0.8, 0.22 * kids.length)
      const a = kids.length === 1 ? base : base - spread / 2 + (spread * i) / (kids.length - 1)
      const r = r2 + (i % 2) * 70
      pos.set(n.id, { x: r * Math.cos(a), y: r * Math.sin(a) })
    })
  }
  return pos
}

function Flow({ data, selectedNode, selectedEdge, onSelectNode, onSelectEdge }: GraphCanvasProps) {
  const rf = useReactFlow()
  const positions = useMemo(() => layout(data), [data])
  const nodes: EntityFlowNode[] = useMemo(() => data.nodes.map((n) => ({
    id: n.id, type: 'entity', position: positions.get(n.id) ?? { x: 0, y: 0 },
    data: { node: n, focus: n.id === data.focus, selected: n.id === selectedNode },
    draggable: true, connectable: false, ariaLabel: `${kindInfo(n.kind).label}: ${n.title}`,
  })), [data, positions, selectedNode])
  const labelled = data.edges.length <= 40
  const edges: Edge[] = useMemo(() => data.edges.map((e) => ({
    id: e.id, source: e.from, target: e.to,
    label: labelled || e.id === selectedEdge ? relationLabel(e.type) : undefined,
    className: ['gedge', !e.current && 'gedge-past', e.id === selectedEdge && 'gedge-selected', e.methods.every((m) => m === 'text_reference') && 'gedge-text'].filter(Boolean).join(' '),
    markerEnd: { type: MarkerType.ArrowClosed, width: 14, height: 14 },
    ariaLabel: `${relationLabel(e.type)}${e.current ? '' : ' (ended)'}`,
    focusable: true,
  })), [data.edges, labelled, selectedEdge])

  useEffect(() => {
    const t = setTimeout(() => rf.fitView({ padding: 0.2, maxZoom: 1, duration: reducedMotion() ? 0 : 300 }), 30)
    return () => clearTimeout(t)
  }, [data, rf])

  return (
    <ReactFlow
      nodes={nodes} edges={edges} nodeTypes={nodeTypes}
      onNodeClick={(_, n) => onSelectNode(n.id)}
      onEdgeClick={(_, e) => onSelectEdge(data.edges.find((x) => x.id === e.id) ?? null)}
      onPaneClick={() => { onSelectNode(null); onSelectEdge(null) }}
      nodesConnectable={false} edgesReconnectable={false} elementsSelectable
      minZoom={0.15} maxZoom={2} fitView fitViewOptions={{ padding: 0.2, maxZoom: 1 }} proOptions={{ hideAttribution: false }}
      aria-label="Organization map"
    >
      <Background gap={24} size={1} color="var(--line)" />
      <Controls showInteractive={false} />
    </ReactFlow>
  )
}

export interface GraphCanvasProps {
  data: GraphData
  selectedNode: string | null
  selectedEdge: string | null
  onSelectNode: (id: string | null) => void
  onSelectEdge: (e: GraphEdge | null) => void
}

export function GraphCanvas(props: GraphCanvasProps) {
  return (
    <div className="graph-canvas">
      <ReactFlowProvider><Flow {...props} /></ReactFlowProvider>
    </div>
  )
}
