import { useMemo, useRef } from 'react'
import { Canvas, useFrame, useThree } from '@react-three/fiber'
import * as THREE from 'three'

/**
 * A purposeful visualization of organizational intelligence: clusters (teams, projects, systems) of entities,
 * linked within and across clusters, with a few wine-coloured "signals" — the moments PRUDENCE pays attention to.
 * Deterministic layout (seeded) so it reads the same on every visit.
 */
function seeded(seed: number) {
  let s = seed
  return () => ((s = (s * 16807) % 2147483647) - 1) / 2147483646
}

interface Graph { positions: Float32Array; colors: Float32Array; sizes: number[]; edges: Float32Array; signals: number[] }

function buildGraph(): Graph {
  const rand = seeded(42)
  const clusters = 7
  const perCluster = 26
  const centers: THREE.Vector3[] = []
  for (let c = 0; c < clusters; c++) {
    const phi = Math.acos(1 - (2 * (c + 0.5)) / clusters)
    const theta = Math.PI * (1 + Math.sqrt(5)) * c
    centers.push(new THREE.Vector3().setFromSphericalCoords(2.25, phi, theta))
  }
  const pts: THREE.Vector3[] = []
  const cluster: number[] = []
  centers.forEach((center, c) => {
    pts.push(center.clone())
    cluster.push(c)
    for (let i = 0; i < perCluster; i++) {
      const r = 0.25 + Math.pow(rand(), 0.7) * 0.95
      const v = new THREE.Vector3(rand() * 2 - 1, rand() * 2 - 1, rand() * 2 - 1).normalize().multiplyScalar(r)
      pts.push(center.clone().add(v))
      cluster.push(c)
    }
  })

  const ink = new THREE.Color('#2b2a27')
  const ash = new THREE.Color('#9a948c')
  const wine = new THREE.Color('#8e2c3e')
  const positions = new Float32Array(pts.length * 3)
  const colors = new Float32Array(pts.length * 3)
  const sizes: number[] = []
  const signals: number[] = []
  pts.forEach((p, i) => {
    positions.set([p.x, p.y, p.z], i * 3)
    const isHub = i % (perCluster + 1) === 0
    const isSignal = !isHub && rand() < 0.05
    if (isSignal) signals.push(i)
    const col = isHub ? ink : isSignal ? wine : ash
    colors.set([col.r, col.g, col.b], i * 3)
    sizes.push(isHub ? 0.075 : isSignal ? 0.055 : 0.03)
  })

  const edges: number[] = []
  for (let i = 0; i < pts.length; i++) {
    const hub = Math.floor(i / (perCluster + 1)) * (perCluster + 1)
    if (i !== hub && rand() < 0.55) edges.push(...pts[i].toArray(), ...pts[hub].toArray())
    for (let j = i + 1; j < pts.length; j++) {
      const d = pts[i].distanceTo(pts[j])
      const same = cluster[i] === cluster[j]
      if ((same && d < 0.42 && rand() < 0.5) || (!same && d < 1.05 && rand() < 0.08)) edges.push(...pts[i].toArray(), ...pts[j].toArray())
    }
  }
  return { positions, colors, sizes, edges: new Float32Array(edges), signals }
}

function Constellation({ animate }: { animate: boolean }) {
  const group = useRef<THREE.Group>(null)
  const nodes = useRef<THREE.InstancedMesh>(null)
  const pulse = useRef<THREE.Mesh[]>([])
  const graph = useMemo(buildGraph, [])
  const { pointer } = useThree()

  const setup = (mesh: THREE.InstancedMesh | null) => {
    if (!mesh) return
    nodes.current = mesh
    const m = new THREE.Matrix4()
    const c = new THREE.Color()
    graph.sizes.forEach((s, i) => {
      m.makeScale(s, s, s).setPosition(graph.positions[i * 3], graph.positions[i * 3 + 1], graph.positions[i * 3 + 2])
      mesh.setMatrixAt(i, m)
      mesh.setColorAt(i, c.setRGB(graph.colors[i * 3], graph.colors[i * 3 + 1], graph.colors[i * 3 + 2]))
    })
    mesh.instanceMatrix.needsUpdate = true
    if (mesh.instanceColor) mesh.instanceColor.needsUpdate = true
  }

  useFrame((state, delta) => {
    const g = group.current
    if (!g) return
    if (animate) g.rotation.y += delta * 0.06
    g.rotation.x = THREE.MathUtils.lerp(g.rotation.x, -pointer.y * 0.18 + 0.15, 0.04)
    g.rotation.z = THREE.MathUtils.lerp(g.rotation.z, pointer.x * 0.06, 0.04)
    const t = state.clock.elapsedTime
    pulse.current.forEach((mesh, k) => {
      if (!mesh) return
      const phase = (t * 0.5 + k * 0.37) % 1
      const s = animate ? 0.06 + phase * 0.28 : 0.16
      mesh.scale.setScalar(s)
      ;(mesh.material as THREE.MeshBasicMaterial).opacity = animate ? (1 - phase) * 0.35 : 0.18
    })
  })

  return (
    <group ref={group}>
      <instancedMesh ref={setup} args={[undefined, undefined, graph.sizes.length]}>
        <sphereGeometry args={[1, 16, 12]} />
        <meshBasicMaterial toneMapped={false} />
      </instancedMesh>
      <lineSegments>
        <bufferGeometry>
          <bufferAttribute attach="attributes-position" args={[graph.edges, 3]} />
        </bufferGeometry>
        <lineBasicMaterial color="#6f6259" transparent opacity={0.16} />
      </lineSegments>
      {graph.signals.map((i, k) => (
        <mesh key={i} position={[graph.positions[i * 3], graph.positions[i * 3 + 1], graph.positions[i * 3 + 2]]}
          ref={(m) => { if (m) pulse.current[k] = m }}>
          <sphereGeometry args={[1, 20, 14]} />
          <meshBasicMaterial color="#b15466" transparent opacity={0.25} depthWrite={false} />
        </mesh>
      ))}
    </group>
  )
}

export default function ConstellationScene({ active, reduceMotion }: { active: boolean; reduceMotion: boolean }) {
  return (
    <Canvas
      dpr={[1, 1.75]}
      camera={{ position: [0, 0, 7.2], fov: 42 }}
      frameloop={!active ? 'never' : reduceMotion ? 'demand' : 'always'}
      gl={{ antialias: true, alpha: true, powerPreference: 'low-power' }}
      aria-hidden
    >
      <Constellation animate={!reduceMotion} />
    </Canvas>
  )
}
