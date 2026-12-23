# 翻译规则（docs/design/i18n-setup-wizard.md 第 4 节）

给做翻译的人（和 AI）看。表在 `Assets/i18n/{语言}.json`，钥匙是简体中文原文。

## 这是什么应用

SmartPhoto：Windows 上的照片管理应用，像 Windows「照片」/ iPhone「照片」。所有处理都在本机，不上传。
功能：图库（按年 / 月 / 日的时间线）、精选回忆（自动挑照片放映、导出视频）、地图、人物与宠物（人脸识别）、
制作贺卡（主要是日本的贺年卡，还有收件人面 = 寄件人 / 收件人地址那一面）、相簿、重复项、最近删除、私密相册（加密）、
备份 / 恢复、从手机导入、无线接收（LocalSend）、文字识别（OCR）、按内容搜索（CLIP 模型）、视觉查询、
编辑（调色、HSL、LUT、修补、提取主体、老照片上色）、对比视图、幻灯片播放。

简体中文原文是正式的书面语（无法…、关闭、添加、您），译文也用各语言正式、简洁的界面写法。

## 格式

- 表是一个 JSON 对象：`"中文原文": "译文"`。
- 钥匙里有 `|`（比如 `开关|打开`）：`|` 前面是说明意思的提示，只翻译后面那部分，译文里不要带提示和 `|`。
- `format: true` 的句子是 .NET `string.Format` 的格式：
  - `{0}`、`{1:N0}`、`{0,5}` 是变量，**每个编号都要出现，不能多也不能少**；顺序可以按语言调整。冒号后面的格式（`N0`、`F1`、`yyyy-MM-dd`）原样保留。
  - 字面的大括号写成 `{{` `}}`（原文里有就照抄）。
- `format: false` 的句子原样显示，没有变量；里面的大括号就是大括号。
- `\n` 是换行，要保留在差不多的位置。
- 单复数（只有英语等要分的语言）：变量里**第一个整数**就是数量、而且后面的名词跟着它变时，写成
  `{"one": "{0:N0} photo", "other": "{0:N0} photos"}`。第一个整数不是那个名词的数量时（比如「{0} / {1} 张」），
  不要分，写成不用变的说法（`{0} / {1} photos` 或 `Photos: {0} / {1}`）。日语、繁中、韩语、越南语不分单复数。
  - 德、法、西、意：和英语一样用 `one` / `other`（法语 0 和 1 都是 `one`）。
  - 俄语：`one`（1、21、101…）、`few`（2–4、22–24…）、`many`（0、5–20、25–30…），再加一个 `other`（写成和 `many` 一样）：
    `{"one": "{0:N0} фотография", "few": "{0:N0} фотографии", "many": "{0:N0} фотографий", "other": "{0:N0} фотографий"}`。
  - 英语表里分了单复数的句子，这几种语言也要分（韩、越除外）；英语没分的，一般不用分。
- 看不出来是给什么用的，看 `uses` 里的代码：`Title =`、`Content =`（按钮）、`Header =`、`ToolTip`、`PlaceholderText`
  这些说明了位置。按钮、页签、菜单要短。

## 语气

- **英语**：Windows 11 / Microsoft 的界面风格。标题和按钮用 sentence case（只有第一个词大写：“Add folder”、“Recently deleted”）；
  说明用完整句子，直接、简短；不要感叹号。用 “you”。
- **日语**：Windows / iPhone 日本語版の UI に合わせる。ボタン・見出しは体言止め（「フォルダーを追加」「最近削除した項目」）、
  説明文は です・ます調。カタカナ語の長音は Microsoft 式（フォルダー、コンピューター、プリンター）。全角括弧「（）」と「、。」を使う。
- **繁體中文**：台灣的用語和標點（資料夾、檔案、影片、螢幕、搜尋、設定、預設、網路、硬碟、記憶體、軟體、連線、
  下載、上傳、列印、支援、資訊、品質、解析度、視窗、選取、儲存、匯入、匯出、相片 → 用「照片」）。用「您」。
  標點用全形：，。、「」（）：；？！。不要留簡體字。

- **한국어**：Windows 11 한국어 UI에 맞춘다. 버튼·제목·메뉴는 명사형（「폴더 추가」「최근 삭제된 항목」），설명은 합니다체（…합니다，…하세요）。
  한자를 쓰지 않는다. 숫자와 단위 사이 띄어쓰기는 Microsoft 식（「사진 3장」「3개 항목」）。
- **Français**：style Windows 11 en français. Vouvoiement. Majuscule seulement au premier mot des titres et boutons
  （« Ajouter un dossier »）. Boutons à l’infinitif. Apostrophe typographique ’, guillemets « », espace insécable（U+00A0）avant : ; ? !
- **Español**：estilo de Windows 11 en español（España / neutro）. Tratamiento de tú（« Selecciona una carpeta »）. Mayúscula solo al principio.
  Botones en infinitivo o imperativo corto como en Windows（« Agregar carpeta »）.
- **Italiano**：stile Windows 11 in italiano. Forma «tu»（« Seleziona una cartella »）. Maiuscola solo all’inizio. Apostrofo ’.
- **Deutsch**：Windows-11-Stil auf Deutsch. Anrede «Sie». Schaltflächen im Infinitiv（„Ordner hinzufügen“）. Anführungszeichen „…“.
  Lange Komposita sind normal, aber Knöpfe und Registerkarten kurz halten.
- **Русский**：стиль Windows 11 на русском. Обращение на «вы»（со строчной буквы）. Кнопки — инфинитив（«Добавить папку»）.
  Кавычки «…». Пишите «е», не «ё»（кроме имен собственных）. Множественное число：см. «Формат».
- **Tiếng Việt**：phong cách Windows 11 tiếng Việt. Xưng hô «bạn». Viết hoa chữ đầu câu / nút. Dùng dấu tiếng Việt đầy đủ, chuẩn Unicode NFC.

## 原文里的日文

做贺卡（年賀状、宛名面）有些地方原文就是日文（「郵便番号」「住所 1（都道府県から番地まで）」）。
日语照抄；英语、繁中照常翻译（日本地址的说法可以保留，比如 “Prefecture”）。

## 词表

| 中文 | English | 日本語 | 繁體中文 |
| --- | --- | --- | --- |
| SmartPhoto | SmartPhoto | SmartPhoto | SmartPhoto |
| 图库 | Library | ライブラリ | 圖庫 |
| 精选回忆 | Memories | メモリー | 精選回憶 |
| 回忆 | memory / memories | メモリー | 回憶 |
| 播放（回忆、幻灯片） | Play | 再生 | 播放 |
| 幻灯片 | slideshow | スライドショー | 投影片放映 |
| 地图 | Map | マップ | 地圖 |
| 人物 | People | 人物 | 人物 |
| 人物与宠物 | People and pets | 人物とペット | 人物與寵物 |
| 宠物 | pets | ペット | 寵物 |
| 制作贺卡 | Make a card | カードを作る | 製作賀卡 |
| 贺卡 | card | カード | 賀卡 |
| 贺年卡（年賀状） | New Year card (nengajō) | 年賀状 | 賀年卡（年賀狀） |
| 收件人面（宛名面） | address side | 宛名面 | 收件人面 |
| 相簿 | Albums / album | アルバム | 相簿 |
| 收藏 | Favorites | お気に入り | 收藏 |
| 实况照片 | Live Photos | Live Photos | 原況照片 |
| 视频 | Videos / video | ビデオ | 影片 |
| 屏幕截图 | Screenshots | スクリーンショット | 螢幕截圖 |
| 已编辑 | Edited | 編集済み | 已編輯 |
| 重复项 | Duplicates | 重複項目 | 重複項目 |
| 最近删除 | Recently deleted | 最近削除した項目 | 最近刪除 |
| 私密相册 | Private album | プライベートアルバム | 私密相簿 |
| 保险库 | vault | 保管庫 | 保險庫 |
| 备份 | Backup / back up | バックアップ | 備份 |
| 恢复（从备份） | Restore | 復元 | 還原 |
| 设置 | Settings | 設定 | 設定 |
| 照片文件夹 | Photo folders | 写真フォルダー | 照片資料夾 |
| 文件夹 | folder | フォルダー | 資料夾 |
| 导入 | Import | インポート | 匯入 |
| 从手机导入 | Import from phone | スマートフォンからインポート | 從手機匯入 |
| 导出 | Export | エクスポート | 匯出 |
| 无线接收 | Wireless receive | ワイヤレス受信 | 無線接收 |
| 文字识别 | Text recognition | 文字認識 | 文字辨識 |
| 照片中的文字 | Text in photos | 写真内の文字 | 照片中的文字 |
| 按内容搜索 | Search by content | 内容で検索 | 依內容搜尋 |
| 视觉查询 | Visual look up | 画像を調べる | 視覺查詢 |
| 搜索 | Search | 検索 | 搜尋 |
| 诊断 | Diagnostics | 診断 | 診斷 |
| 索引列表 | Index list | インデックス一覧 | 索引清單 |
| 关于 | About | このアプリについて | 關於 |
| 外观 | Appearance | 外観 | 外觀 |
| 默认应用 | Default app | 既定のアプリ | 預設應用程式 |
| 时间线 | timeline | タイムライン | 時間軸 |
| 缩略图 | thumbnail | サムネイル | 縮圖 |
| 编辑（照片） | Edit | 編集 | 編輯 |
| 调整 | Adjust | 調整 | 調整 |
| 滤镜 | Filters | フィルター | 濾鏡 |
| 修图（去掉瑕疵） | Retouch | レタッチ | 修圖 |
| 提取主体 | Cut out subject | 被写体を切り抜く | 去背 |
| 老照片上色 | Colorize old photos | 古い写真のカラー化 | 舊照片上色 |
| 对比 | Compare | 比較 | 比較 |
| 模型包 | model package | モデルパッケージ | 模型套件 |
| 选择 | Select | 選択 | 選取 |
| 取消 | Cancel | キャンセル | 取消 |
| 确定 | OK | OK | 確定 |
| 删除 | Delete | 削除 | 刪除 |
| 保存 | Save | 保存 | 儲存 |
| 关闭（窗口、面板） | Close | 閉じる | 關閉 |
| 开启 / 关闭（开关） | On / Off; Turn on / Turn off | オン / オフ | 開啟 / 關閉 |
| 重新启动 SmartPhoto | restart SmartPhoto | SmartPhoto を再起動 | 重新啟動 SmartPhoto |
| 张（照片的量词） | photo(s) | 枚 | 張 |
| 个视频 | video(s) | 本 | 部影片 |
| 项 | item(s) | 件 / 項目 | 項 |
| 拍摄日期 | Date taken | 撮影日 | 拍攝日期 |
| 位置 | Location | 場所 | 位置 |
| 地名 | place name | 地名 | 地名 |
| 简易地图 | simple map | 簡易マップ | 簡易地圖 |
| 在线地图 | online map | オンラインマップ | 線上地圖 |
| sidecar（.smartphoto.json） | sidecar | サイドカー | 附屬檔（sidecar） |
| 识别（人脸、文字） | recognize / detect | 認識 | 辨識 |
| 分析 | analyze | 分析 | 分析 |
| 本机 / 此电脑 | this PC | この PC | 本機 / 此電腦 |
| 移动硬盘 | external drive | 外付けドライブ | 外接硬碟 |
| 云盘 | cloud drive | クラウドドライブ | 雲端硬碟 |


## 词表（第 5 步的 7 种语言）

| 中文 | 한국어 | Français | Español | Italiano | Deutsch | Русский | Tiếng Việt |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 图库 | 라이브러리 | Bibliothèque | Biblioteca | Libreria | Bibliothek | Библиотека | Thư viện |
| 精选回忆 / 回忆 | 추억 | Souvenirs / souvenir | Recuerdos / recuerdo | Ricordi / ricordo | Erinnerungen / Erinnerung | Воспоминания / воспоминание | Kỷ niệm |
| 播放 | 재생 | Lire | Reproducir | Riproduci | Wiedergeben | Воспроизвести | Phát |
| 幻灯片 | 슬라이드 쇼 | diaporama | presentación | presentazione | Diashow | слайд-шоу | trình chiếu |
| 地图 | 지도 | Carte | Mapa | Mappa | Karte | Карта | Bản đồ |
| 人物 | 인물 | Personnes | Personas | Persone | Personen | Люди | Mọi người |
| 人物与宠物 | 인물 및 반려동물 | Personnes et animaux | Personas y mascotas | Persone e animali | Personen und Haustiere | Люди и питомцы | Người và thú cưng |
| 制作贺卡 | 카드 만들기 | Créer une carte | Crear una tarjeta | Crea un biglietto | Karte erstellen | Создать открытку | Tạo thiệp |
| 贺卡 | 카드 | carte | tarjeta | biglietto | Karte | открытка | thiệp |
| 贺年卡（年賀状） | 연하장 | carte de Nouvel An (nengajō) | tarjeta de Año Nuevo (nengajō) | biglietto di Capodanno (nengajō) | Neujahrskarte (Nengajō) | новогодняя открытка (нэнгадзё) | thiệp chúc Tết (nengajō) |
| 收件人面（宛名面） | 주소면 | côté adresse | cara de la dirección | lato indirizzo | Adressseite | сторона с адресом | mặt địa chỉ |
| 相簿 | 앨범 | Albums / album | Álbumes / álbum | Album | Alben / Album | Альбомы / альбом | Album |
| 收藏 | 즐겨찾기 | Favoris | Favoritos | Preferiti | Favoriten | Избранное | Yêu thích |
| 实况照片 | Live Photos | Live Photos | Live Photos | Live Photos | Live Photos | Live Photos | Live Photos |
| 视频 | 동영상 | Vidéos / vidéo | Vídeos / vídeo | Video | Videos / Video | Видео | Video |
| 屏幕截图 | 스크린샷 | Captures d’écran | Capturas de pantalla | Screenshot | Screenshots | Снимки экрана | Ảnh chụp màn hình |
| 已编辑 | 편집됨 | Modifiées | Editadas | Modificate | Bearbeitet | Измененные | Đã chỉnh sửa |
| 重复项 | 중복 항목 | Doublons | Duplicados | Duplicati | Duplikate | Дубликаты | Mục trùng lặp |
| 最近删除 | 최근 삭제된 항목 | Supprimés récemment | Eliminados recientemente | Eliminati di recente | Zuletzt gelöscht | Недавно удаленные | Đã xóa gần đây |
| 私密相册 | 비공개 앨범 | Album privé | Álbum privado | Album privato | Privates Album | Личный альбом | Album riêng tư |
| 保险库 | 보관함 | coffre-fort | caja fuerte | cassaforte | Tresor | хранилище | kho bảo mật |
| 备份 | 백업 | Sauvegarde / sauvegarder | Copia de seguridad / hacer una copia de seguridad | Backup / eseguire il backup | Sicherung / sichern | Резервная копия / создать резервную копию | Sao lưu |
| 恢复（从备份） | 복원 | Restaurer | Restaurar | Ripristina | Wiederherstellen | Восстановить | Khôi phục |
| 设置 | 설정 | Paramètres | Configuración | Impostazioni | Einstellungen | Параметры | Cài đặt |
| 照片文件夹 | 사진 폴더 | Dossiers de photos | Carpetas de fotos | Cartelle foto | Fotoordner | Папки с фотографиями | Thư mục ảnh |
| 文件夹 | 폴더 | dossier | carpeta | cartella | Ordner | папка | thư mục |
| 导入 | 가져오기 | Importer | Importar | Importa | Importieren | Импорт | Nhập |
| 从手机导入 | 휴대폰에서 가져오기 | Importer depuis le téléphone | Importar desde el teléfono | Importa dal telefono | Vom Telefon importieren | Импорт с телефона | Nhập từ điện thoại |
| 导出 | 내보내기 | Exporter | Exportar | Esporta | Exportieren | Экспорт | Xuất |
| 无线接收 | 무선 수신 | Réception sans fil | Recepción inalámbrica | Ricezione wireless | Drahtloser Empfang | Беспроводной прием | Nhận không dây |
| 文字识别 | 텍스트 인식 | Reconnaissance de texte | Reconocimiento de texto | Riconoscimento del testo | Texterkennung | Распознавание текста | Nhận dạng văn bản |
| 照片中的文字 | 사진 속 텍스트 | Texte dans les photos | Texto en las fotos | Testo nelle foto | Text in Fotos | Текст на фотографиях | Văn bản trong ảnh |
| 按内容搜索 | 내용으로 검색 | Recherche par contenu | Búsqueda por contenido | Ricerca per contenuto | Inhaltssuche | Поиск по содержимому | Tìm theo nội dung |
| 视觉查询 | 시각 정보 찾기 | Recherche visuelle | Búsqueda visual | Ricerca visiva | Visuelle Suche | Визуальный поиск | Tra cứu hình ảnh |
| 搜索 | 검색 | Rechercher | Buscar | Cerca | Suchen | Поиск | Tìm kiếm |
| 诊断 | 진단 | Diagnostics | Diagnóstico | Diagnostica | Diagnose | Диагностика | Chẩn đoán |
| 索引列表 | 인덱스 목록 | Liste d’index | Lista del índice | Elenco indice | Indexliste | Список индекса | Danh sách chỉ mục |
| 关于 | 정보 | À propos | Acerca de | Informazioni | Info | О программе | Giới thiệu |
| 外观 | 모양 | Apparence | Apariencia | Aspetto | Darstellung | Внешний вид | Giao diện |
| 默认应用 | 기본 앱 | Application par défaut | Aplicación predeterminada | App predefinita | Standard-App | Приложение по умолчанию | Ứng dụng mặc định |
| 时间线 | 타임라인 | chronologie | escala de tiempo | sequenza temporale | Zeitachse | временная шкала | dòng thời gian |
| 缩略图 | 미리 보기 이미지 | miniature | miniatura | miniatura | Miniaturansicht | эскиз | hình thu nhỏ |
| 编辑（照片） | 편집 | Modifier | Editar | Modifica | Bearbeiten | Изменить | Chỉnh sửa |
| 调整 | 조정 | Ajuster | Ajustar | Regola | Anpassen | Настроить | Điều chỉnh |
| 滤镜 | 필터 | Filtres | Filtros | Filtri | Filter | Фильтры | Bộ lọc |
| 修图 | 리터치 | Retouche | Retoque | Ritocco | Retusche | Ретушь | Sửa khuyết điểm |
| 提取主体 | 피사체 오려내기 | Détourer le sujet | Recortar el sujeto | Ritaglia soggetto | Motiv freistellen | Вырезать объект | Tách chủ thể |
| 老照片上色 | 오래된 사진 컬러화 | Coloriser les anciennes photos | Colorear fotos antiguas | Colorizza vecchie foto | Alte Fotos kolorieren | Раскрашивание старых фото | Tô màu ảnh cũ |
| 对比 | 비교 | Comparer | Comparar | Confronta | Vergleichen | Сравнить | So sánh |
| 模型包 | 모델 패키지 | package de modèle | paquete de modelo | pacchetto del modello | Modellpaket | пакет модели | gói mô hình |
| 选择 | 선택 | Sélectionner | Seleccionar | Seleziona | Auswählen | Выбрать | Chọn |
| 取消 | 취소 | Annuler | Cancelar | Annulla | Abbrechen | Отмена | Hủy |
| 确定 | 확인 | OK | Aceptar | OK | OK | ОК | OK |
| 删除 | 삭제 | Supprimer | Eliminar | Elimina | Löschen | Удалить | Xóa |
| 保存 | 저장 | Enregistrer | Guardar | Salva | Speichern | Сохранить | Lưu |
| 关闭（窗口、面板） | 닫기 | Fermer | Cerrar | Chiudi | Schließen | Закрыть | Đóng |
| 开启 / 关闭（开关） | 켬 / 끔 | Activé / Désactivé | Activado / Desactivado | Attivato / Disattivato | Ein / Aus | Вкл. / Выкл. | Bật / Tắt |
| 重新启动 SmartPhoto | SmartPhoto 다시 시작 | redémarrer SmartPhoto | reiniciar SmartPhoto | riavviare SmartPhoto | SmartPhoto neu starten | перезапустить SmartPhoto | khởi động lại SmartPhoto |
| 张（照片） | 장 | photo(s) | foto(s) | foto | Foto(s) | фото | ảnh |
| 个视频 | 개 | vidéo(s) | vídeo(s) | video | Video(s) | видео | video |
| 项 | 개 항목 | élément(s) | elemento(s) | elemento / elementi | Element(e) | элемент(ы) | mục |
| 拍摄日期 | 촬영 날짜 | Date de prise de vue | Fecha de captura | Data dello scatto | Aufnahmedatum | Дата съемки | Ngày chụp |
| 位置 | 위치 | Lieu | Ubicación | Luogo | Ort | Местоположение | Vị trí |
| 地名 | 지명 | nom de lieu | nombre del lugar | nome del luogo | Ortsname | название места | địa danh |
| 简易地图 | 간이 지도 | carte simplifiée | mapa simple | mappa semplice | einfache Karte | простая карта | bản đồ đơn giản |
| 在线地图 | 온라인 지도 | carte en ligne | mapa en línea | mappa online | Onlinekarte | онлайн-карта | bản đồ trực tuyến |
| sidecar（.smartphoto.json） | 사이드카 파일 | fichier sidecar | archivo sidecar | file sidecar | Sidecar-Datei | файл sidecar | tệp sidecar |
| 识别（人脸、文字） | 인식 | reconnaître | reconocer | riconoscere | erkennen | распознать | nhận dạng |
| 本机 / 此电脑 | 이 PC | ce PC | este equipo | questo PC | dieser PC | этот компьютер | PC này |
| 移动硬盘 | 외장 드라이브 | disque externe | unidad externa | unità esterna | externes Laufwerk | внешний диск | ổ đĩa ngoài |
| 云盘 | 클라우드 드라이브 | stockage cloud | almacenamiento en la nube | archiviazione cloud | Cloudspeicher | облачное хранилище | lưu trữ đám mây |
