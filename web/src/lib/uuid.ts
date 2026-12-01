// 安全上下文 polyfill：crypto.randomUUID 仅在 https / localhost 下存在。
// 本平台面向内网部署，用户常用 http://<局域网IP>:<端口> 直连，
// 该来源属于「非安全上下文」，crypto.randomUUID 为 undefined，会导致
// 所有写操作（保存配置/发布任务/提交补充/探测/取消/重试/交付…）在发送前抛出
// TypeError，被前端统一显示为“无法连接服务端 API”。
// 这里提供 RFC 4122 v4 兜底实现，只依赖 crypto.getRandomValues（非安全上下文亦可用）
// 或退化为 Math.random，保证局域网明文 http 访问也能正常生成 operationId。
type CryptoLike = {
  randomUUID?: () => string
  getRandomValues?: (array: Uint8Array) => Uint8Array
}

const cryptoObj = globalThis.crypto as unknown as CryptoLike | undefined

function fallbackUuid(): string {
  const bytes = new Uint8Array(16)
  if (cryptoObj && typeof cryptoObj.getRandomValues === 'function') {
    cryptoObj.getRandomValues(bytes)
  } else {
    for (let i = 0; i < 16; i += 1) bytes[i] = (Math.random() * 256) | 0
  }
  // version 4
  bytes[6] = (bytes[6] & 0x0f) | 0x40
  // variant 10xx
  bytes[8] = (bytes[8] & 0x3f) | 0x80
  const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, '0'))
  return (
    `${hex.slice(0, 4).join('')}-${hex.slice(4, 6).join('')}-` +
    `${hex.slice(6, 8).join('')}-${hex.slice(8, 10).join('')}-` +
    `${hex.slice(10, 16).join('')}`
  )
}

if (cryptoObj && typeof cryptoObj.randomUUID !== 'function') {
  try {
    Object.defineProperty(cryptoObj, 'randomUUID', {
      value: fallbackUuid,
      configurable: true,
      writable: true,
    })
  } catch {
    try {
      const proto = (globalThis as { Crypto?: { prototype: CryptoLike } }).Crypto
        ?.prototype
      if (proto && typeof proto.randomUUID !== 'function') {
        Object.defineProperty(proto, 'randomUUID', {
          value: fallbackUuid,
          configurable: true,
          writable: true,
        })
      }
    } catch {
      // 无法注入时静默忽略，避免阻断启动
    }
  }
}

export {}
