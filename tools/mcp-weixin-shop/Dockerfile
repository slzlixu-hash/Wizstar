# 构建上下文就是本目录（Node 服务没有共享的 CPM 文件）：
#   docker build -t mcp-weixin-shop:1.0.0 Tools/mcp-weixin-shop
FROM node:22-alpine

ENV NODE_ENV=production \
    WXSHOP_PORT=5204

WORKDIR /app

# 零依赖：没有 npm install，也不需要 node_modules
COPY package.json ./
COPY src ./src
COPY Catalog ./Catalog

# 幂等账本落在 /app/data，部署时必须挂持久卷
RUN mkdir -p /app/data && chown -R node:node /app
USER node
VOLUME ["/app/data"]

EXPOSE 5204

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
  CMD node -e "fetch('http://127.0.0.1:'+(process.env.WXSHOP_PORT||5204)+'/healthz').then(r=>process.exit(r.ok?0:1)).catch(()=>process.exit(1))"

CMD ["node", "src/index.js"]
