# FuFuJiii 接口说明

FuFuJiii 保留上游的页面深链接接口。品牌变更不修改技术 URI scheme `com.mindful.android`、Flutter package `mindful` 或持久化标识，它们不是对外产品名称。

开发版只读查询与规则操作应优先使用[ADB 控制说明与 screenUsage 契约](../../docs/operations/dev-tooling.md)。这些入口受 debug/DUMP 权限保护；不授予系统权限、不绕过校验或直接写数据库。

以下页面路由来自当前源码，仅为静态接口说明，本文未进行设备调用。冷启动、授权与访问保护状态可能影响能否进入页面。具体实现见 [app_routes.dart](../lib/config/navigation/app_routes.dart) 与 [navigation_service.dart](../lib/config/navigation/navigation_service.dart)。

## 已有页面路由

### OPEN
>  [!Tip]
> ### _com.mindful.android://open_
> 按现有路由与参数打开页面。
          
  * ### `/home`  
    - **Description:** Opens the home screen on the specified tab.  
    - **Example:** `com.mindful.android://open/home?tab=1`
    - **Parameters:**  
      - `tab` (Optional)  
          - `0` → Dashboard (Default)  
          - `1` → Statistics  
          - `2` → Notifications  
          - `3` → Bedtime  
          
  * ### `/focus`  
    - **Description:** Opens the focus screen on the specified tab.  
    - **Example:** `com.mindful.android://open/focus?tab=1`
    - **Parameters:**  
      - `tab` (Optional)  
          - `0` → Focus (Default)  
          - `1` → Timeline  
          
  * ### `/activeSession`  
    - **Description:** Opens the active session screen.  
    - **Example:** `com.mindful.android://open/activeSession`
  
  * ### `/appDashboard`  
    - **Description:** Opens the app's dashboard screen with the specified parameters.  
    - **Example:** `com.mindful.android://open/appDashboard?package=com.instagram.android&usageType=1&day=2025-06-28`
    - **Parameters:**  
      - `package` (Required)
          - Package name of the targeted app  
          
      - `usageType` (Optional)  
          - `0` → Screen usage (Default)  
          - `1` → Network usage  
          
      - `day` (Optional)  
          - Targeted day's date formatted as string (yyyy-mm-dd)
          - Date today (Default)  
         
      
  * ### `/notifications`  
    - **Description:** Opens the batched notifications screen on the specified tab.  
    - **Example:** `com.mindful.android://open/notifications?tab=1`
    - **Parameters:**  
      - `tab` (Optional)  
          - `0` → Notifications (Default)  
          - `1` → Timeline
    
          
  * ### `/parentalControls`  
    - **Description:** Opens the parental and invincible mode controls screen.  
    - **Example:** `com.mindful.android://open/parentalControls`
  
  * ### `/restrictionGroups`  
    - **Description:** Opens the restriction groups screen.  
    - **Example:** `com.mindful.android://open/restrictionGroups`

  * ### `/shortsBlocking`  
    - **Description:** Opens the shorts blocking screen.  
    - **Example:** `com.mindful.android://open/shortsBlocking`
   
  * ### `/websitesBlocking`  
    - **Description:** Opens the websites blocking screen.  
    - **Example:** `com.mindful.android://open/websitesBlocking`
          
  * ### `/settings`  
    - **Description:** Opens the settings screen on the specified tab.  
    - **Example:** `com.mindful.android://open/settings?tab=1`
    - **Parameters:**  
      - `tab` (Optional)  
          - `0` → General (Default)  
          - `1` → Database  
          - `2` → About  
  
  * ### `/changeLogs`  
    - **Description:** Opens the latest changelogs screen.  
    - **Example:** `com.mindful.android://open/changeLogs`

## 新增功能页面

- `/aiReview`：AI 近期复盘；只在机主显式分析时联网，选择建议仅预填策略草案，不自动生成或保存规则。
- `/supervision`：本地监督与提醒。
- `/aiPolicy`：AI 策略草案；打开页面不会自动请求模型。机主配置端点后须显式生成，确认才写入规则。

不将旧规划中的 `execute` 深链接或第三方事件广播描述为已实现接口。程序化写操作以开发版控制协议支持的命令为准。

## 手工深链接示例

先确认显式指定的设备已安装开发包。以下命令会在该设备打开应用页面，本文未执行它：

```powershell
adb -s SERIAL shell am start -W -a android.intent.action.VIEW -d "com.mindful.android://open/home?tab=1" -p com.mindful.android.fufujiii.debug
```

将 `SERIAL` 替换为目标设备序列号；不使用默认设备，不自动安装或授予权限。release 或其他 applicationId 应按真实安装包核对，不照抄开发包名。

深链接主要用于页面导航，不证明规则已保存、服务已运行或底层使用事件查询成功。原作许可与归属见[开源来源说明](ORIGIN.md)。
