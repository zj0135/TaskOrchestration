<script setup lang="ts">
import { onMounted, onUnmounted, ref, watch } from 'vue'
import { useRuntime } from '../stores/runtime'

const canvasRef = ref<HTMLCanvasElement | null>(null)
const runtime = useRuntime()

let rafId = 0
let targetEnergy = 0.25
let currentEnergy = 0.25

watch(
  () => ({
    online: runtime.status?.runnerOnline ?? false,
    active: runtime.status?.activeWorkCount ?? 0,
  }),
  (val) => {
    if (val.active > 0) targetEnergy = 0.9
    else if (val.online) targetEnergy = 0.45
    else targetEnergy = 0.2
  },
  { immediate: true },
)

onMounted(() => {
  const canvas = canvasRef.value
  if (!canvas) return

  const prefersReduced = window.matchMedia('(prefers-reduced-motion: reduce)').matches
  const pointer = { x: 0.5, y: 0.35, tx: 0.5, ty: 0.35 }

  const onPointerMove = (e: PointerEvent) => {
    pointer.tx = e.clientX / Math.max(1, window.innerWidth)
    pointer.ty = 1.0 - e.clientY / Math.max(1, window.innerHeight)
  }
  window.addEventListener('pointermove', onPointerMove, { passive: true })

  const gl = canvas.getContext('webgl2', {
    alpha: false,
    antialias: false,
    depth: false,
    stencil: false,
    powerPreference: 'low-power',
  })

  if (gl) {
    const vertSrc = `#version 300 es
      in vec2 a_pos;
      out vec2 v_uv;
      void main() {
        v_uv = a_pos * 0.5 + 0.5;
        gl_Position = vec4(a_pos, 0.0, 1.0);
      }
    `
    const fragSrc = `#version 300 es
      precision highp float;
      in vec2 v_uv;
      out vec4 outColor;
      uniform vec2 u_res;
      uniform vec2 u_mouse;
      uniform float u_time;
      uniform float u_energy;

      float hash(vec2 p) {
        p = fract(p * vec2(123.34, 456.21));
        p += dot(p, p + 45.32);
        return fract(p.x * p.y);
      }

      float noise(vec2 p) {
        vec2 i = floor(p);
        vec2 f = fract(p);
        vec2 u = f * f * (3.0 - 2.0 * f);
        float a = hash(i);
        float b = hash(i + vec2(1.0, 0.0));
        float c = hash(i + vec2(0.0, 1.0));
        float d = hash(i + vec2(1.0, 1.0));
        return mix(mix(a, b, u.x), mix(c, d, u.x), u.y);
      }

      float fbm(vec2 p) {
        float v = 0.0;
        float a = 0.5;
        mat2 rot = mat2(0.80, 0.60, -0.60, 0.80);
        for (int i = 0; i < 4; i++) {
          v += a * noise(p);
          p = rot * p * 2.02 + vec2(1.7, 9.2);
          a *= 0.5;
        }
        return v;
      }

      void main() {
        vec2 uv = v_uv;
        float aspect = u_res.x / max(1.0, u_res.y);
        vec2 p = (uv - 0.5) * vec2(aspect, 1.0);
        vec2 m = (u_mouse - 0.5) * vec2(aspect, 1.0);

        float t = u_time * (0.06 + 0.03 * u_energy);
        float distMouse = length(p - m);
        float mouseGlow = exp(-distMouse * 2.8);

        vec2 q = vec2(fbm(p * 1.35 + vec2(t * 0.35, -t * 0.22)),
                      fbm(p * 1.35 + vec2(-t * 0.25, t * 0.3)));
        vec2 r = vec2(fbm(p * 1.65 + 1.4 * q + vec2(t * 0.18, 0.4) + mouseGlow * 0.2),
                      fbm(p * 1.65 + 1.4 * q + vec2(1.7, -t * 0.2)));
        float f = fbm(p * 1.25 + 1.3 * r);

        // Delicate architectural contour hairlines
        float contour = abs(fract(f * 7.5 - t * 0.12) - 0.5);
        float line = smoothstep(0.035, 0.0, contour);

        // Luminous porcelain alabaster palette
        vec3 base = vec3(0.962, 0.969, 0.986);
        vec3 iceBlue = vec3(0.875, 0.922, 0.996);
        vec3 mistMint = vec3(0.865, 0.968, 0.965);
        vec3 lavender = vec3(0.915, 0.898, 0.992);
        vec3 cobalt = vec3(0.145, 0.388, 0.922);

        vec3 col = base;
        col = mix(col, iceBlue, smoothstep(0.28, 0.82, f) * 0.72);
        col = mix(col, lavender, smoothstep(0.55, 0.94, q.x) * 0.45);
        col = mix(col, mistMint, smoothstep(0.50, 0.90, r.y) * (0.42 + 0.22 * u_energy));

        // Interactive cursor luminous caustic
        col = mix(col, vec3(0.84, 0.91, 1.0), mouseGlow * (0.38 + 0.16 * u_energy));
        col = mix(col, cobalt, line * (0.045 + 0.055 * mouseGlow + 0.025 * u_energy));

        // Subtle architectural grid
        vec2 gridUv = fract(gl_FragCoord.xy / 64.0);
        float grid = step(0.986, gridUv.x) + step(0.986, gridUv.y);
        col = mix(col, vec3(0.76, 0.81, 0.90), clamp(grid, 0.0, 1.0) * 0.16);

        // Soft edge framing
        float vig = smoothstep(1.45, 0.28, length(p * vec2(0.85, 1.0)));
        col *= mix(0.965, 1.0, vig);

        outColor = vec4(col, 1.0);
      }
    `

    const compile = (type: number, source: string) => {
      const s = gl.createShader(type)
      if (!s) return null
      gl.shaderSource(s, source)
      gl.compileShader(s)
      if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) {
        gl.deleteShader(s)
        return null
      }
      return s
    }

    const vs = compile(gl.VERTEX_SHADER, vertSrc)
    const fs = compile(gl.FRAGMENT_SHADER, fragSrc)
    const program = vs && fs ? gl.createProgram() : null

    if (program && vs && fs) {
      gl.attachShader(program, vs)
      gl.attachShader(program, fs)
      gl.linkProgram(program)

      const buffer = gl.createBuffer()
      gl.bindBuffer(gl.ARRAY_BUFFER, buffer)
      gl.bufferData(
        gl.ARRAY_BUFFER,
        new Float32Array([-1, -1, 1, -1, -1, 1, -1, 1, 1, -1, 1, 1]),
        gl.STATIC_DRAW,
      )
      const loc = gl.getAttribLocation(program, 'a_pos')
      gl.enableVertexAttribArray(loc)
      gl.vertexAttribPointer(loc, 2, gl.FLOAT, false, 0, 0)

      const uRes = gl.getUniformLocation(program, 'u_res')
      const uMouse = gl.getUniformLocation(program, 'u_mouse')
      const uTime = gl.getUniformLocation(program, 'u_time')
      const uEnergy = gl.getUniformLocation(program, 'u_energy')

      const resize = () => {
        const dpr = Math.min(window.devicePixelRatio || 1, 1.5)
        const w = Math.floor(window.innerWidth * dpr * 0.75)
        const h = Math.floor(window.innerHeight * dpr * 0.75)
        if (canvas.width !== w || canvas.height !== h) {
          canvas.width = w
          canvas.height = h
          gl.viewport(0, 0, w, h)
        }
      }
      resize()
      window.addEventListener('resize', resize, { passive: true })

      const start = performance.now()
      const render = (now: number) => {
        pointer.x += (pointer.tx - pointer.x) * 0.06
        pointer.y += (pointer.ty - pointer.y) * 0.06
        currentEnergy += (targetEnergy - currentEnergy) * 0.04

        gl.useProgram(program)
        gl.uniform2f(uRes, canvas.width, canvas.height)
        gl.uniform2f(uMouse, pointer.x, pointer.y)
        gl.uniform1f(uTime, prefersReduced ? 12.0 : (now - start) * 0.001)
        gl.uniform1f(uEnergy, currentEnergy)
        gl.drawArrays(gl.TRIANGLES, 0, 6)

        if (!prefersReduced) {
          rafId = requestAnimationFrame(render)
        }
      }
      rafId = requestAnimationFrame(render)

      onUnmounted(() => {
        cancelAnimationFrame(rafId)
        window.removeEventListener('pointermove', onPointerMove)
        window.removeEventListener('resize', resize)
        gl.deleteProgram(program)
        gl.deleteShader(vs)
        gl.deleteShader(fs)
        gl.deleteBuffer(buffer)
      })
      return
    }
  }

  const ctx = canvas.getContext('2d')
  if (!ctx) return
  const resize2d = () => {
    canvas.width = window.innerWidth
    canvas.height = window.innerHeight
  }
  resize2d()
  window.addEventListener('resize', resize2d, { passive: true })
  const draw2d = () => {
    const { width, height } = canvas
    ctx.fillStyle = '#f5f7fb'
    ctx.fillRect(0, 0, width, height)
    const g = ctx.createRadialGradient(
      pointer.tx * width,
      (1 - pointer.ty) * height,
      20,
      pointer.tx * width,
      (1 - pointer.ty) * height,
      width * 0.55,
    )
    g.addColorStop(0, 'rgba(37, 99, 235, 0.08)')
    g.addColorStop(1, 'transparent')
    ctx.fillStyle = g
    ctx.fillRect(0, 0, width, height)
  }
  draw2d()
  onUnmounted(() => {
    window.removeEventListener('pointermove', onPointerMove)
    window.removeEventListener('resize', resize2d)
  })
})
</script>

<template>
  <canvas ref="canvasRef" class="ambient-canvas" aria-hidden="true" />
  <div class="ambient-noise" aria-hidden="true" />
</template>
