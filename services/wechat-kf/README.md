# 微信客服接收服务

futools 通过这项服务接收一个专用微信客服会话的文字和普通文件。Mac 应用只连接部署好的 HTTPS 服务。微信客服的凭证始终由接收服务持有。

## 企业微信配置

由企业微信管理员创建或选定一个专用微信客服账号，记录客服账号 ID（`open_kfid`），并在后台获取它的客服链接。为接收服务配置可调用微信客服接口的自建应用，再把该客服账号加入 API 管理范围。使用自建应用的 Secret 获取访问凭证。 [微信客服接入](https://developer.work.weixin.qq.com/document/path/94638) · [获取客服链接](https://developer.work.weixin.qq.com/document/path/94665)

把下列配置保存到服务器上的私有环境文件。用服务器的实际信息替换示例值。设备密钥可用 `openssl rand -hex 32` 生成。

```dotenv
WECOM_CORP_ID=ww_example
WECOM_SECRET=your_customer_service_app_secret
WECOM_CALLBACK_TOKEN=your_callback_token
WECOM_ENCODING_AES_KEY=your_43_character_encoding_aes_key
WECOM_OPEN_KFID=wk_example
WECOM_CONTACT_URL=https://work.weixin.qq.com/kfid/example
FUTOOLS_RELAY_BEARER_TOKEN=your_random_64_character_device_token
FUTOOLS_RELAY_DATA_DIR=/var/lib/futools-wechat-kf
FUTOOLS_RELAY_HOST=127.0.0.1
FUTOOLS_RELAY_PORT=8788
```

分配一个微信服务器可访问的 HTTPS 域名，由反向代理转发到本机端口。以下是 Caddy 的例子。

```caddyfile
inbox.example.com {
    reverse_proxy 127.0.0.1:8788
}
```

使用 Node.js 22.13 或更高版本运行接收服务，并保持它在线。环境文件和数据目录存放在源码仓库外，运行账号需能读写数据目录。

```sh
node --env-file=/path/to/private/wechat-kf.env services/wechat-kf/relay.mjs
```

在企业微信的接收消息配置中填入 `https://inbox.example.com/wecom/callback`，并填入与部署环境一致的 Token 和 EncodingAESKey。企业微信完成 URL 校验后才会推送事件。若后台要求可信 IP，填写接收服务器的固定出口公网 IP。 [企微接收消息和事件](https://developer.work.weixin.qq.com/document/path/94670)

## Mac 首次绑定

1. 在 futools 菜单栏打开「微信收件…」，点「微信客服收件（可选）」，填写「HTTPS 中继地址」和「设备令牌」。令牌与服务端的 `FUTOOLS_RELAY_BEARER_TOKEN` 一致。
2. 用你现在的手机微信扫描显示的客服会话二维码，在该会话里把绑定码原样发送一次。
3. 提示已连接后，在同一个会话发文字或文件。Mac 收件后约 5 秒的菜单栏气泡会提示按 **⌘V**。

接收服务只交付首次绑定的微信用户发来的内容。绑定码用于确认发件人身份。Mac 应用把设备密钥保存到钥匙串，已下载文件可在「打开收件文件夹」中找到。服务保留未取走的内容最多 24 小时。 [微信客服文件大小限制](https://developer.work.weixin.qq.com/document/path/94670)

## 本地验证

```sh
node --test services/wechat-kf/*.test.mjs
```

这些测试使用合成的微信客服回调和文件。真实收件需完成企业微信后台授权、回调校验与手机绑定。
