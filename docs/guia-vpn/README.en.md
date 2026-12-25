# Connect the VPN in Aurora Mail

[Español](README.md) · [PDF](Aurora-Mail-VPN-Guide.pdf)

The VPN works only inside Aurora Mail; the rest of your PC keeps its normal connection. You need a Proton account: a free one is enough. What to click or check is marked in red. The screenshots show the app in Spanish, but the buttons are in the same place in English. Labels on the Proton website may differ slightly.

## 1. Open the Proton window

In Aurora Mail, go to **Settings › VPN** and click **Sign in with Proton VPN**. The first time, "Countries ready" will be empty, which is normal.

![Open the Proton window](1-abrir.jpg)

## 2. Sign in and go to downloads

Sign in to your Proton account, then click **Go to downloads** at the top. Do not download the Android, Windows or other apps: you do not need them.

![Sign in and go to downloads](2-descargas.jpg)

## 3. Scroll down and enter a name

Scroll down to **WireGuard configuration** and type a name you will recognise, such as **AuroraMail-US**.

![Scroll down and enter a name](3-nombre.jpg)

## 4. Choose Windows and click Create

Select **Windows** and keep the **free server** configurations selected. Proton suggests a server; in the screenshot it is **US-FREE#106** (United States). If that is the country you want, click **Create**. For another country, scroll down a little, open it in the list and create the configuration from the **Action** column.

![Choose Windows and click Create](4-crear.jpg)

## 5. Download the configuration

Click **Download**. There is no file to find or open: Aurora Mail adds it for you. The key is covered here because it is private; do not share yours.

![Download the configuration](5-descargar.jpg)

## 6. Connect

"Ready" appears at the top with the name of the country. Click **Connect**.

![Connect](6-conectar.jpg)

## 7. Check that it is on

It should say **Connected** and show **VPN** with the country at the top. To go back to your normal connection, click **Turn off the VPN**.

![Check that it is on](7-conectada.jpg)

## From then on

You do not need to repeat these steps. Use the **VPN** button at the top to turn it on or off, or to switch between the countries you have added.

## If something goes wrong

- **I cannot find the download:** click **Go to downloads** and scroll down to "WireGuard configuration".
- **It says the download is not a WireGuard file:** you clicked the download for one of the apps. Use the one in step 5.
- **Gmail or Outlook asks you to confirm it is you:** this can happen when you change country. Only confirm if you have just connected the VPN.
- **Mail does not arrive while the VPN is on:** if the VPN drops, mail waits. Click **Reconnect** or turn off the VPN.
- **It stopped connecting after a year:** the configuration expires. Proton shows the date when you create it; repeat steps 1 to 6.

Aurora Mail is not affiliated with Proton.
